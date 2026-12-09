using System.Globalization;
using NldServer.Json;
using NldServer.Proto;
using NldServer.Random;

namespace NldServer.Domain;

/// <summary>
/// 营地资源派遣核心服务：处理编队保存（<c>mid=172</c>）、开始派遣（<c>mid=165</c>）、
/// 撤回取消（<c>mid=166</c>）、钻石加速（<c>mid=173</c>）、单领/按地图/全领奖励（<c>mid=167</c>），
/// 以及登录补全与心跳到期自动完成推送（<c>mid=164</c>）。
/// </summary>
public sealed class DispatchService
{
    private readonly PlayerState _state;
    private readonly ShopConfig _shopConfig;
    private readonly CultivationConfig _cultivation;
    private readonly IMailSink _mail;
    private readonly IClock _clock;
    private readonly PythonRandom _random;
    private readonly long _battlePassSeason;

    public DispatchService(
        PlayerState state,
        ShopConfig shopConfig,
        CultivationConfig cultivation,
        IMailSink mail,
        IClock clock,
        PythonRandom? random = null,
        long battlePassSeason = BattlePassService.CurrentSeason)
    {
        _state = state;
        _shopConfig = shopConfig;
        _cultivation = cultivation;
        _mail = mail;
        _clock = clock;
        _random = random ?? new PythonRandom(null);
        _battlePassSeason = battlePassSeason;
    }

    // =====================================================================
    // mid=172 保存派遣编队
    // =====================================================================

    public ShopService.OpReply CreateDispatchTeam(Messages.CreateDispatchTeamReq req, bool saveEnabled)
    {
        const int mid = 172;
        if (!saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(mid))], $"[dispatch] create_team no-save region={req.RegionId} teams={req.Teams.Length}");

        var cfg = DispatchData.GetConfig(req.RegionId);
        if (cfg is null)
            return Error(mid, DispatchData.OP_DISPATCH_SCHEMA_NOT_EXIST, $"[dispatch] create_team rejected unknown region={req.RegionId}");

        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            var nowSec = _clock.UnixSeconds;
            PromoteExpired(data, nowSec);

            if (!IsTaskUnlocked(data, cfg))
                return Error(mid, DispatchData.OP_ACTOR_LEVEL_NOT_ENOUGH, $"[dispatch] create_team locked region={req.RegionId}");

            var existing = DispatchState.GetTask(data, req.RegionId);
            if (existing is { Status: DispatchData.STATUS_RUNNING or DispatchData.STATUS_FINISH })
                return Error(mid, DispatchData.OP_DISPATCH_STATUS_ERROR, $"[dispatch] create_team bad_status region={req.RegionId} status={existing.Status}");

            if (req.Teams.Length > cfg.MaxTeamsCount)
                return Error(mid, DispatchData.OP_DISPATCH_TEAMS_LIMIT, $"[dispatch] create_team limit region={req.RegionId} count={req.Teams.Length}>{cfg.MaxTeamsCount}");

            var validationErr = ValidateTeams(data, req.Teams, req.RegionId);
            if (validationErr != 0)
                return Error(mid, validationErr, $"[dispatch] create_team invalid region={req.RegionId} rc={validationErr}");

            var keptTeams = req.Teams.Where(HasAnyUnit).OrderBy(t => t.Index).ToList();
            var buffIds = EvaluateBuffs(data, cfg, keptTeams, nowSec);

            var nextRec = new DispatchState.DispatchTaskRecord
            {
                Id = cfg.Id,
                Status = DispatchData.STATUS_NONE,
                StartTime = 0,
                EndTime = 0,
                IsFirst = existing?.IsFirst ?? false,
                BuffIds = buffIds,
                RunTeamsIdx = [],
                Teams = keptTeams
            };
            DispatchState.SetTask(data, nextRec);
            _state.SaveUnderLock();

            var m164 = Messages.BuildMid164([nextRec.ToWire()]);
            return new ShopService.OpReply(
                0,
                [new(164, m164), new(10, Messages.BuildMid10(mid))],
                $"[dispatch] create_team ok region={cfg.Id} teams={keptTeams.Count} buffs=[{string.Join(",", buffIds)}]");
        });
    }

    // =====================================================================
    // mid=165 开始派遣
    // =====================================================================

    public ShopService.OpReply Start(long regionId, bool saveEnabled)
    {
        const int mid = 165;
        if (!saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(mid))], $"[dispatch] start no-save region={regionId}");

        var cfg = DispatchData.GetConfig(regionId);
        if (cfg is null)
            return Error(mid, DispatchData.OP_DISPATCH_SCHEMA_NOT_EXIST, $"[dispatch] start rejected unknown region={regionId}");

        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            var nowSec = _clock.UnixSeconds;
            PromoteExpired(data, nowSec);

            if (!IsTaskUnlocked(data, cfg))
                return Error(mid, DispatchData.OP_ACTOR_LEVEL_NOT_ENOUGH, $"[dispatch] start locked region={regionId}");

            var rec = DispatchState.GetTask(data, regionId);
            if (rec is null || rec.Teams.Count == 0 || rec.Teams.All(t => t.Commander <= 0))
                return Error(mid, DispatchData.OP_DISPATCH_NO_TEAMS, $"[dispatch] start rejected no teams region={regionId}");

            if (rec.Status is not (DispatchData.STATUS_NONE or DispatchData.STATUS_CLAIM))
                return Error(mid, DispatchData.OP_DISPATCH_STATUS_ERROR, $"[dispatch] start rejected status={rec.Status} region={regionId}");

            var validationErr = ValidateTeams(data, rec.Teams, regionId);
            if (validationErr != 0)
                return Error(mid, validationErr, $"[dispatch] start invalid teams region={regionId} rc={validationErr}");

            rec.BuffIds = EvaluateBuffs(data, cfg, rec.Teams, nowSec);
            var duration = ComputeDuration(cfg, rec.BuffIds);
            rec.Status = DispatchData.STATUS_RUNNING;
            rec.StartTime = nowSec;
            rec.EndTime = nowSec + duration;
            rec.RunTeamsIdx = rec.Teams.Where(t => t.Commander > 0).Select(t => t.Index).ToList();

            DispatchState.SetTask(data, rec);
            _state.SaveUnderLock();

            var m164 = Messages.BuildMid164([rec.ToWire()]);
            return new ShopService.OpReply(
                0,
                [new(164, m164), new(10, Messages.BuildMid10(mid))],
                $"[dispatch] start ok region={regionId} duration={duration}s end={rec.EndTime} buffs=[{string.Join(",", rec.BuffIds)}]");
        });
    }

    // =====================================================================
    // mid=166 取消（召回）派遣
    // =====================================================================

    public ShopService.OpReply Cancel(long regionId, bool saveEnabled)
    {
        const int mid = 166;
        if (!saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(mid))], $"[dispatch] cancel no-save region={regionId}");

        var cfg = DispatchData.GetConfig(regionId);
        if (cfg is null)
            return Error(mid, DispatchData.OP_DISPATCH_SCHEMA_NOT_EXIST, $"[dispatch] cancel rejected unknown region={regionId}");

        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            var nowSec = _clock.UnixSeconds;
            PromoteExpired(data, nowSec);

            var rec = DispatchState.GetTask(data, regionId);
            if (rec is null)
                return Error(mid, DispatchData.OP_DISPATCH_NOT_EXIST, $"[dispatch] cancel missing record region={regionId}");

            if (rec.Status != DispatchData.STATUS_RUNNING)
                return Error(mid, DispatchData.OP_DISPATCH_STATUS_ERROR, $"[dispatch] cancel bad_status={rec.Status} region={regionId}");

            rec.Status = DispatchData.STATUS_NONE;
            rec.StartTime = 0;
            rec.EndTime = 0;
            rec.RunTeamsIdx.Clear();
            rec.BuffIds = EvaluateBuffs(data, cfg, rec.Teams, nowSec);

            DispatchState.SetTask(data, rec);
            _state.SaveUnderLock();

            var m164 = Messages.BuildMid164([rec.ToWire()]);
            return new ShopService.OpReply(
                0,
                [new(164, m164), new(10, Messages.BuildMid10(mid))],
                $"[dispatch] cancel ok region={regionId}");
        });
    }

    // =====================================================================
    // mid=173 钻石动态加速
    // =====================================================================

    public ShopService.OpReply Accelerate(long regionId, bool saveEnabled)
    {
        const int mid = 173;
        if (!saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(mid))], $"[dispatch] accel no-save region={regionId}");

        var cfg = DispatchData.GetConfig(regionId);
        if (cfg is null)
            return Error(mid, DispatchData.OP_DISPATCH_SCHEMA_NOT_EXIST, $"[dispatch] accel rejected unknown region={regionId}");

        if (cfg.AccelCurrencyId <= 0 || cfg.AccelBasePrice < 0 || cfg.DispatchTime <= 0)
            return Error(mid, DispatchData.OP_DISPATCH_ACCEL_SCHEMA_ERROR, $"[dispatch] accel bad config region={regionId}");

        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            var nowSec = _clock.UnixSeconds;
            PromoteExpired(data, nowSec);

            var rec = DispatchState.GetTask(data, regionId);
            if (rec is null)
                return Error(mid, DispatchData.OP_DISPATCH_NOT_EXIST, $"[dispatch] accel missing record region={regionId}");

            if (rec.Status != DispatchData.STATUS_RUNNING)
                return Error(mid, DispatchData.OP_DISPATCH_STATUS_ERROR, $"[dispatch] accel bad_status={rec.Status} region={regionId}");

            var cost = ComputeAccelerateCost(cfg, rec.EndTime, nowSec);
            if (PlayerState.ItemCount(data, cfg.AccelCurrencyId) < cost)
                return Error(mid, DispatchData.OP_DISPATCH_COST_NOT_ENOUGH, $"[dispatch] accel insufficient cost={cost} region={regionId}");

            var trackTasks = TaskService.IsActive(data);
            var tracker = new TaskTracker();
            var fullSync = trackTasks && TaskService.EnsureSynced(
                data, _mail, _clock.UtcNow, nowSec, tracker, _battlePassSeason, evaluate: false).FullSyncNeeded;

            if (cost > 0)
                ItemLedger.ConsumeItem(data, cfg.AccelCurrencyId, cost, track: trackTasks, tracker: tracker);

            rec.Status = DispatchData.STATUS_FINISH;
            rec.EndTime = nowSec;
            DispatchState.SetTask(data, rec);

            if (trackTasks && tracker.Changed)
                TaskService.EvaluateAll(data, tracker, _battlePassSeason);

            _state.SaveUnderLock();

            var frames = new List<GachaEngine.Message>
            {
                new(12, Messages.BuildMid12ForState(data))
            };
            ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);
            frames.Add(new(164, Messages.BuildMid164([rec.ToWire()])));
            frames.Add(new(10, Messages.BuildMid10(mid)));

            return new ShopService.OpReply(
                0,
                frames.ToArray(),
                $"[dispatch] accel ok region={regionId} cost={cfg.AccelCurrencyId}x{cost}");
        });
    }

    // =====================================================================
    // mid=167 领取派遣奖励（单领 / 按区域全领 / 主界面全局全领）
    // =====================================================================

    public ShopService.OpReply Claim(Messages.DispatchClaimReq req, bool saveEnabled)
    {
        const int mid = 167;
        if (!saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(mid))], $"[dispatch] claim no-save single={req.SingleClaim} region={req.RegionId}");

        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            var nowSec = _clock.UnixSeconds;
            var promoted = PromoteExpired(data, nowSec);

            List<DispatchState.DispatchTaskRecord> targets;
            if (req.SingleClaim)
            {
                if (DispatchData.GetConfig(req.RegionId) is null)
                {
                    if (promoted) _state.SaveUnderLock();
                    return Error(mid, DispatchData.OP_DISPATCH_SCHEMA_NOT_EXIST, $"[dispatch] claim unknown task={req.RegionId}");
                }

                var single = DispatchState.GetTask(data, req.RegionId);
                if (single is null)
                {
                    if (promoted) _state.SaveUnderLock();
                    return Error(mid, DispatchData.OP_DISPATCH_NOT_EXIST, $"[dispatch] claim missing task={req.RegionId}");
                }
                if (single.Status != DispatchData.STATUS_FINISH)
                {
                    if (promoted) _state.SaveUnderLock();
                    return Error(mid, DispatchData.OP_DISPATCH_NOT_FINISHED, $"[dispatch] claim not_finished task={req.RegionId} status={single.Status}");
                }

                targets = [single];
            }
            else if (req.RegionId > 0)
            {
                if (DispatchData.GetMap(req.RegionId) is null)
                {
                    if (promoted) _state.SaveUnderLock();
                    return Error(mid, DispatchData.OP_DISPATCH_MAP_NOT_EXIST, $"[dispatch] claim unknown map={req.RegionId}");
                }

                targets = DispatchState.AllTasks(data)
                    .Where(r => r.Status == DispatchData.STATUS_FINISH && DispatchData.GetConfig(r.Id)?.MapId == req.RegionId)
                    .ToList();
                if (targets.Count == 0)
                {
                    if (promoted) _state.SaveUnderLock();
                    return Error(mid, DispatchData.OP_DISPATCH_NOT_FINISH, $"[dispatch] claim none finished in map={req.RegionId}");
                }
            }
            else
            {
                targets = DispatchState.AllTasks(data)
                    .Where(r => r.Status == DispatchData.STATUS_FINISH)
                    .ToList();
                if (targets.Count == 0)
                {
                    if (promoted) _state.SaveUnderLock();
                    return Error(mid, DispatchData.OP_DISPATCH_NOT_FINISH, "[dispatch] claim none finished globally");
                }
            }

            var trackTasks = TaskService.IsActive(data);
            var tracker = new TaskTracker();
            var fullSync = trackTasks && TaskService.EnsureSynced(
                data, _mail, _clock.UtcNow, nowSec, tracker, _battlePassSeason, evaluate: false).FullSyncNeeded;

            var combinedOutcome = new ShopService.GrantOutcome();
            var updatedWires = new List<Messages.DispatchInfoWire>(targets.Count);

            foreach (var rec in targets)
            {
                var cfg = DispatchData.GetConfig(rec.Id)!;
                var rateBonusPct = ComputeRewardRateBonus(rec.BuffIds);
                if (!rec.IsFirst && cfg.FirstRewardIds.Length > 0)
                {
                    GrantPoolList(data, cfg.FirstRewardIds, 0L, nowSec, tracker, combinedOutcome);
                    rec.IsFirst = true;
                }
                GrantPoolList(data, cfg.NormalRewardIds, rateBonusPct, nowSec, tracker, combinedOutcome);
                GrantPoolList(data, cfg.RewardIds, rateBonusPct, nowSec, tracker, combinedOutcome);
                var extraPools = CollectExtraRewardPools(rec.BuffIds);
                if (extraPools.Length > 0)
                    GrantPoolList(data, extraPools, 0L, nowSec, tracker, combinedOutcome);

                rec.Status = DispatchData.STATUS_NONE;
                rec.StartTime = 0;
                rec.EndTime = 0;
                rec.RunTeamsIdx.Clear();
                rec.BuffIds = EvaluateBuffs(data, cfg, rec.Teams, nowSec);
                DispatchState.SetTask(data, rec);
                updatedWires.Add(rec.ToWire());
            }

            if (trackTasks)
            {
                tracker.OnDispatchDone(data, targets.Count);
                TaskService.EvaluateAll(data, tracker, _battlePassSeason);
            }

            _state.SaveUnderLock();

            var mergedRewards = TaskService.Merge(combinedOutcome.DisplayRewards);
            var frames = new List<GachaEngine.Message>();
            if (mergedRewards.Count > 0)
            {
                frames.Add(new(23, Messages.BuildMid23(
                    DispatchData.SRC_DISPATCH,
                    req.SingleClaim ? req.RegionId : 0L,
                    mergedRewards.Select(r => r.Id).ToArray(),
                    mergedRewards.Select(r => r.Count).ToArray())));
            }
            frames.Add(new(12, Messages.BuildMid12ForState(data)));
            if (combinedOutcome.AddedCharacters.Count > 0)
                frames.Add(new(13, Messages.BuildMid13(data.Map("chars"), PlayerState.AllVehiclesRaw(data), 0, combinedOutcome.AddedCharacters.ToArray())));
            if (combinedOutcome.AddedVehicles.Count > 0)
                frames.Add(new(13, Messages.BuildMid13(new OrderedMap(), combinedOutcome.AddedVehicles, isAll: 0)));
            ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);
            frames.Add(new(164, Messages.BuildMid164(updatedWires)));
            frames.Add(new(10, Messages.BuildMid10(mid)));

            return new ShopService.OpReply(
                0,
                frames.ToArray(),
                $"[dispatch] claim ok single={req.SingleClaim} region={req.RegionId} count={targets.Count} rewards={mergedRewards.Count}");
        });
    }

    // =====================================================================
    // 登录补全与心跳到期自动完成
    // =====================================================================

    /// <summary>
    /// 检查是否有正在进行的派遣已到达完成时间并转为 <c>STATUS_FINISH</c>。
    /// 调用方必须已持有 <see cref="StateAccess.Gate"/>。
    /// </summary>
    public static bool PromoteExpired(OrderedMap data, long nowSec)
    {
        if (!DispatchState.IsActive(data)) return false;
        var changed = false;
        foreach (var rec in DispatchState.AllTasks(data))
        {
            if (rec.Status == DispatchData.STATUS_RUNNING && rec.EndTime > 0 && rec.EndTime <= nowSec)
            {
                rec.Status = DispatchData.STATUS_FINISH;
                DispatchState.SetTask(data, rec);
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>构造完整 <c>G_Clt_ActorDispatch</c>(mid=164) 载荷（调用方需持锁）。</summary>
    public static byte[] BuildFullMid164(OrderedMap data) =>
        Messages.BuildMid164(DispatchState.AllTasks(data).Select(r => r.ToWire()).ToArray());

    /// <summary>心跳轮询：若存在到期派遣则推进为 Finish、落盘并返回待下发的 <c>mid=164</c> body。</summary>
    public byte[]? PollFinishedFrame()
    {
        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            if (!DispatchState.IsActive(data)) return null;
            if (!PromoteExpired(data, _clock.UnixSeconds)) return null;
            _state.SaveUnderLock();
            return BuildFullMid164(data);
        });
    }

    // =====================================================================
    // 条件计算、耗时、加速费用与奖励辅助
    // =====================================================================

    public static bool IsTaskUnlocked(OrderedMap data, DispatchData.DispatchConfigDef cfg, long? nowSec = null) =>
        nowSec is { } ts
            ? ShopService.IsGoodsUnlocked(data, cfg.Unlocks, ts)
            : ShopService.IsGoodsUnlocked(data, cfg.Unlocks);

    public static List<long> EvaluateBuffs(
        OrderedMap data,
        DispatchData.DispatchConfigDef cfg,
        IReadOnlyList<Teams.TeamInfo> teams,
        long nowSec)
    {
        var active = new List<long>();
        var units = CollectUniqueUnits(teams);

        for (var i = 0; i < cfg.Restrictions.Length; i++)
        {
            if (i >= cfg.BuffIds.Length) break;
            var buffId = cfg.BuffIds[i];
            if (buffId <= 0) continue;
            if (MatchesRestriction(cfg.Restrictions[i], units))
                active.Add(buffId);
        }

        if (data.Map("logic").Int(PlayerState.Key(DispatchData.PREMIUM_LOGIC_ID)) > nowSec)
            active.Add(DispatchData.PREMIUM_BUFF_ID);

        return active;
    }

    public static long ComputeDuration(DispatchData.DispatchConfigDef cfg, IReadOnlyList<long> buffIds)
    {
        long reducePct = 0;
        foreach (var bid in buffIds)
        {
            if (DispatchData.GetBuff(bid) is { BuffType: DispatchData.BUFF_TYPE_SHORTEN_TIME } buff)
                reducePct += buff.BuffValue;
        }
        reducePct = Math.Clamp(reducePct, 0L, 99L);
        var duration = Math.Round(cfg.DispatchTime * (1.0 - reducePct / 100.0));
        return Math.Max(1L, (long)duration);
    }

    public static long ComputeAccelerateCost(DispatchData.DispatchConfigDef cfg, long endTime, long nowSec)
    {
        if (!cfg.DynamicAccelerationCost) return Math.Max(0L, cfg.AccelBasePrice);
        var remaining = Math.Max(0L, endTime - nowSec);
        if (remaining == 0 || cfg.DispatchTime <= 0 || cfg.AccelBasePrice <= 0) return 0L;
        var ratio = (float)remaining / cfg.DispatchTime;
        return Math.Max(0L, (long)MathF.Ceiling(ratio * cfg.AccelBasePrice));
    }

    private void GrantPoolList(
        OrderedMap data,
        long[] rewardPoolIds,
        long rateBonusPct,
        long nowSec,
        TaskTracker tracker,
        ShopService.GrantOutcome combinedOutcome)
    {
        foreach (var poolId in rewardPoolIds)
        {
            if (!DispatchData.Rewards.TryGetValue(poolId, out var entries)) continue;
            foreach (var entry in entries)
            {
                if (entry.IsOptional && (_random.GetRandBits(1) & 1UL) == 0UL) continue;

                var qty = entry.Count;
                if (!entry.IsOptional && rateBonusPct > 0)
                    qty = (long)Math.Round(qty * (1.0 + rateBonusPct / 100.0));

                if (qty <= 0) continue;

                var sub = ShopService.GrantItemOrPack(
                    data, _shopConfig, _cultivation, entry.ItemId, qty, nowSec, tracker, _battlePassSeason);
                combinedOutcome.DisplayRewards.AddRange(sub.DisplayRewards);
                combinedOutcome.AddedCharacters.AddRange(sub.AddedCharacters);
                combinedOutcome.AddedVehicles.AddRange(sub.AddedVehicles);
                foreach (var (k, v) in sub.LogicDelta)
                    combinedOutcome.LogicDelta[k] = v;
            }
        }
    }

    private static long[] CollectExtraRewardPools(IReadOnlyList<long> buffIds)
    {
        var extra = new List<long>();
        foreach (var bid in buffIds)
        {
            if (DispatchData.GetBuff(bid) is { BuffType: DispatchData.BUFF_TYPE_ADD_REWARD, BuffValue: > 0 } buff)
                extra.Add(buff.BuffValue);
        }
        return extra.ToArray();
    }

    private static long ComputeRewardRateBonus(IReadOnlyList<long> buffIds)
    {
        long pct = 0;
        foreach (var bid in buffIds)
        {
            if (DispatchData.GetBuff(bid) is { BuffType: DispatchData.BUFF_TYPE_REWARD_RATE } buff)
                pct += buff.BuffValue;
        }
        return pct;
    }

    private static int ValidateTeams(OrderedMap data, IReadOnlyList<Teams.TeamInfo> teams, long selfTaskId)
    {
        var seenIndexes = new HashSet<long>();
        var taskUnits = new HashSet<long>();
        var chars = data.Map("chars");

        foreach (var team in teams)
        {
            if (team.Index < 0 || !seenIndexes.Add(team.Index))
                return DispatchData.OP_DISPATCH_TEAM_PARAM_ERROR;

            if (!HasAnyUnit(team)) continue;

            // 编队带成员时必须指定合法指挥官（不能为 0，也不能把载具放入指挥官槽）。
            if (team.Commander <= 0 || TeamData.IsVehicleId(team.Commander))
                return DispatchData.OP_DISPATCH_TEAM_PARAM_ERROR;

            var perTeam = new HashSet<long> { team.Commander };
            foreach (var uid in team.UnitIds)
                if (uid > 0) perTeam.Add(uid);

            foreach (var uid in perTeam)
            {
                if (!IsUnitOwned(data, chars, uid))
                    return DispatchData.OP_DISPATCH_TEAM_PARAM_ERROR;
                if (!taskUnits.Add(uid))
                    return DispatchData.OP_DISPATCH_TEAM_PARAM_ERROR;
            }
        }

        if (taskUnits.Count > 0)
        {
            foreach (var other in DispatchState.AllTasks(data))
            {
                if (other.Id == selfTaskId) continue;
                if (other.Status is not (DispatchData.STATUS_RUNNING or DispatchData.STATUS_FINISH)) continue;
                foreach (var busyUnit in CollectUniqueUnits(other.Teams))
                    if (taskUnits.Contains(busyUnit))
                        return DispatchData.OP_DISPATCH_UNIT_RUNNING;
            }
        }

        return DispatchData.OP_OK;
    }

    private static bool IsUnitOwned(OrderedMap data, OrderedMap chars, long unitId)
    {
        if (unitId <= 0) return false;
        if (unitId >= 300000L) return PlayerState.HasVehicle(data, unitId);
        return chars.ContainsKey(PlayerState.Key(unitId));
    }

    private static bool HasAnyUnit(Teams.TeamInfo team) =>
        team.Commander > 0 || team.UnitIds.Any(id => id > 0);

    private static HashSet<long> CollectUniqueUnits(IReadOnlyList<Teams.TeamInfo> teams)
    {
        var units = new HashSet<long>();
        foreach (var team in teams)
        {
            if (team.Commander > 0) units.Add(team.Commander);
            foreach (var uid in team.UnitIds)
                if (uid > 0) units.Add(uid);
        }
        return units;
    }

    private static bool MatchesRestriction(string expr, HashSet<long> units)
    {
        if (string.IsNullOrWhiteSpace(expr)) return true;
        var trimmed = expr.Trim();
        if (!trimmed.StartsWith("TeamFactionCount(", StringComparison.Ordinal) || !trimmed.EndsWith(')'))
            return false;

        var inner = trimmed["TeamFactionCount(".Length..^1].Split(',');
        if (inner.Length < 3) return false;

        if (!int.TryParse(inner[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var faction) ||
            !int.TryParse(inner[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var min) ||
            !int.TryParse(inner[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var max))
            return false;

        var matched = 0;
        foreach (var uid in units)
            if (DispatchData.GetUnitFaction(uid) == faction) matched++;

        return matched >= min && matched <= max;
    }

    private static ShopService.OpReply Error(int mid, int rc, string log) =>
        new(rc, [new(10, Messages.BuildMid10(mid, rc))], log);
}
