using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 指挥官技能权威领域服务：
/// <list type="bullet">
/// <item>登录全量同步（<c>mid=44 G_Clt_ActorPlayerSkill clear=true</c>）与指挥官升级自动解锁增量推送（<c>clear=false</c>）。</item>
/// <item>技能解锁/升级请求校验、层级总等级门槛检查、原子扣费与持久化（<c>mid=45 Clt_G_PlayerSkillUpgrade</c>）。</item>
/// </list>
/// </summary>
public sealed class PlayerSkillService
{
    private readonly PlayerState _state;
    private readonly IMailSink _mail;
    private readonly IClock _clock;
    private readonly long _battlePassSeason;

    public PlayerSkillService(
        PlayerState state,
        IMailSink mail,
        IClock clock,
        long battlePassSeason = BattlePassService.CurrentSeason)
    {
        _state = state;
        _mail = mail;
        _clock = clock;
        _battlePassSeason = battlePassSeason;
    }

    public sealed record UpgradeReply(int OpResult, GachaEngine.Message[] Frames, string LogLine);

    private static UpgradeReply Error(int code, string logLine) =>
        new(code, [new(10, Messages.BuildMid10(45, code))], logLine);

    /// <summary>
    /// 按当前指挥官等级（<c>props[8]</c>）同步已达标的基础解锁技能（写入等级 1），
    /// 返回本次新增解锁的 <c>(Id, Level)</c> 列表。调用方须持有 <see cref="StateAccess.Gate"/>。
    /// </summary>
    public static List<(long Id, long Level)> SyncUnlockedByActorLevel(OrderedMap data)
    {
        var actorLevel = Math.Max(ActorLevelTable.MinLevel, data.Map("props").Int("8", ActorLevelTable.MinLevel));
        var unlocked = new List<(long Id, long Level)>();
        foreach (var def in PlayerSkillData.All)
        {
            if (actorLevel < def.UnlockActorLevel) continue;
            if (PlayerSkillState.GetStoredLevel(data, def.Id) > 0) continue;
            PlayerSkillState.SetLevel(data, def.Id, 1L);
            unlocked.Add((def.Id, 1L));
        }
        return unlocked;
    }

    /// <summary>构造登录全量 <c>mid=44 G_Clt_ActorPlayerSkill</c>（<c>clear=true</c>）。</summary>
    public static byte[] BuildLoginMid44(OrderedMap data) =>
        Messages.BuildMid44ActorPlayerSkill(clear: true, PlayerSkillState.GetEffectiveLevels(data));

    /// <summary>处理 <c>mid=45 Clt_G_PlayerSkillUpgrade</c> 解锁/升级请求。</summary>
    public UpgradeReply Upgrade(Messages.PlayerSkillUpgradeReq req, bool saveEnabled)
    {
        if (!saveEnabled)
            return new(Consts.OP_OK, [new(10, Messages.BuildMid10(45))], $"[skill] upgrade no-save id={req.SkillId} lv={req.Level}");

        return StateAccess.Run(() =>
        {
            if (req.SkillId <= 0)
                return Error(Consts.OP_PLAYER_SKILL_PARAM_ERROR, $"[skill] upgrade bad id={req.SkillId}");
            if (!PlayerSkillData.TryGet(req.SkillId, out var def))
                return Error(Consts.OP_PLAYER_SKILL_NOT_EXIST, $"[skill] upgrade unknown id={req.SkillId}");

            return UpgradeWithDefCore(_state.Data, def, req.Level, saveAction: _state.SaveUnderLock);
        });
    }

    public UpgradeReply UpgradeWithDef(PlayerSkillData.SkillDef def, long targetLevel) =>
        StateAccess.Run(() => UpgradeWithDefCore(_state.Data, def, targetLevel, saveAction: _state.SaveUnderLock));

    private UpgradeReply UpgradeWithDefCore(OrderedMap data, PlayerSkillData.SkillDef def, long targetLevel, Action saveAction)
    {
        if (!PlayerSkillData.TryGetLayerRequiredTotalLevel(def.Layer, out var requiredTotalLevel))
            return Error(Consts.OP_PLAYER_SKILL_LAYER_CFG_ERROR, $"[skill] upgrade invalid layer id={def.Id} layer={def.Layer}");

        // 先只读计算有效等级与总等级，全部校验通过后再落盘自动解锁状态，防止拒绝分支污染内存吞掉 mid=44
        var effectiveLevels = PlayerSkillState.GetEffectiveLevels(data);
        var currentLevel = effectiveLevels.FirstOrDefault(s => s.Id == def.Id).Level;

        if (currentLevel >= def.MaxLevel)
            return Error(Consts.OP_PLAYER_SKILL_IS_FULL, $"[skill] upgrade full id={def.Id} lv={currentLevel}/{def.MaxLevel}");

        if (targetLevel <= 0 || targetLevel <= currentLevel || targetLevel > def.MaxLevel)
            return Error(Consts.OP_PLAYER_SKILL_PARAM_ERROR, $"[skill] upgrade bad target id={def.Id} cur={currentLevel} target={targetLevel}");

        var sumLevel = effectiveLevels.Sum(s => s.Level);
        if (def.Layer > 0 && sumLevel < requiredTotalLevel)
            return Error(Consts.OP_PLAYER_SKILL_LAYER_NOT_OPEN, $"[skill] upgrade layer locked id={def.Id} layer={def.Layer} sum={sumLevel} need={requiredTotalLevel}");

        var costs = new Dictionary<long, long>();
        for (var lv = (int)currentLevel + 1; lv <= targetLevel; lv++)
        {
            foreach (var cost in PlayerSkillData.GetStepCost(def.Id, lv))
            {
                if (cost.Count > 0)
                    costs[cost.Id] = checked(costs.GetValueOrDefault(cost.Id) + cost.Count);
            }
        }

        foreach (var (itemId, need) in costs)
        {
            if (PlayerState.ItemCount(data, itemId) < need)
                return Error(Consts.OP_PLAYER_SKILL_COST_NOT_ENOUGH, $"[skill] upgrade cost not enough id={def.Id} item={itemId} need={need} have={PlayerState.ItemCount(data, itemId)}");
        }

        var syncedOnUpgrade = SyncUnlockedByActorLevel(data);

        var trackTasks = TaskService.IsActive(data);
        var tracker = new TaskTracker();
        var fullSync = trackTasks && TaskService.EnsureSynced(
            data, _mail, _clock.UtcNow, _clock.UnixSeconds, tracker, _battlePassSeason, evaluate: false).FullSyncNeeded;

        foreach (var (itemId, need) in costs.OrderBy(kv => kv.Key))
            ItemLedger.ConsumeItem(data, itemId, need, track: trackTasks, tracker: tracker);

        PlayerSkillState.SetLevel(data, def.Id, targetLevel);
        if (trackTasks)
            TaskService.EvaluateAll(data, tracker, _battlePassSeason);

        saveAction();

        var deltaSkills = new List<(long Id, long Level)>();
        foreach (var (uid, ulv) in syncedOnUpgrade)
        {
            if (uid != def.Id)
                deltaSkills.Add((uid, ulv));
        }
        deltaSkills.Add((def.Id, targetLevel));
        deltaSkills.Sort((a, b) => a.Id.CompareTo(b.Id));

        var frames = new List<GachaEngine.Message>();
        if (costs.Count > 0)
        {
            var changedItems = costs.Keys.Order().ToArray();
            frames.Add(new(12, Messages.BuildMid12ForState(data, isAll: 0, onlyIds: changedItems)));
        }
        frames.Add(new(44, Messages.BuildMid44ActorPlayerSkill(clear: false, deltaSkills)));
        ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);
        frames.Add(new(10, Messages.BuildMid10(45)));

        return new(
            Consts.OP_OK,
            frames.ToArray(),
            $"[skill] upgrade ok id={def.Id} lv={currentLevel}->{targetLevel} sum={sumLevel}->{sumLevel + (targetLevel - currentLevel)}");
    }
}
