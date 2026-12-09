using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 体力自然恢复服务：每 <c>EnergyPointRecoverTime</c>（默认 240 秒）恢复 1 点体力（<c>item 4</c>），
/// 上限为当前指挥官等级对应的 <see cref="ActorLevelTable.GetMaxEnergy"/>。
/// 恢复锚点持久化在 <c>logic[4]</c>（<see cref="Consts.L_ENERGY_RECOVER_TIME"/>）。
/// </summary>
public sealed class EnergyService
{
    public const int DefaultRecoverSeconds = 240;

    /// <summary>旧版将签到计数错误记在 logic[4] 且无时间戳含义的小整数上限。</summary>
    private const long LegacySignCountThreshold = 100_000L;

    public readonly record struct SettleResult(
        long Gained,
        bool Changed,
        long TimerValue,
        long CurrentEnergy,
        int MaxEnergy);

    private readonly PlayerState _state;
    private readonly ShopConfig _shopConfig;
    private readonly IClock _clock;

    public EnergyService(PlayerState state, ShopConfig shopConfig, IClock clock)
    {
        _state = state;
        _shopConfig = shopConfig;
        _clock = clock;
    }

    public int IntervalSeconds => Math.Max(1, _shopConfig.Global.EnergyRecoverSeconds > 0
        ? _shopConfig.Global.EnergyRecoverSeconds
        : DefaultRecoverSeconds);

    /// <summary>
    /// 仅在存档启用且处于真实玩家进度（新手奖励开启或任务系统已激活）时启用自然回体，
    /// 避免在 G0-G3 静态 oracle 回放中额外修改或下发体力与 logic[4]。
    /// </summary>
    public static bool IsEnabled(Options options, OrderedMap data)
        => options.Save != 0 && (options.TutorialReward != 0 || TaskService.IsActive(data));

    /// <summary>
    /// 将旧存档误放在 <c>logic[4]</c> 的累计签到天数迁移至正确的 <c>logic[7]</c>（SignCount）。
    /// 仅当 <c>logic[7]</c> 尚不存在且存在有效签到锚点 <c>logic[24]</c>、且 <c>logic[4]</c> 为小整数计数时迁移。
    /// </summary>
    public static bool MigrateLegacySignCountIfNeeded(OrderedMap data)
    {
        var logic = data.Map("logic");
        var oldKey = PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME); // "4"
        var newKey = PlayerState.Key(Consts.LOGIC_SIGN_COUNT);           // "7"
        var signTimeKey = PlayerState.Key(Consts.L_SIGNTIME);       // "24"
        if (logic.ContainsKey(newKey)) return false;
        if (logic.Int(signTimeKey) <= 0) return false;
        if (!logic.ContainsKey(oldKey)) return false;

        var val = logic.Int(oldKey);
        if (val < 0 || val >= LegacySignCountThreshold) return false;

        if (val > 0) logic[newKey] = val;
        logic.Remove(oldKey);
        return true;
    }

    /// <summary>
    /// 结算从上次锚点 <c>logic[4]</c> 到 <paramref name="nowSec"/> 为止自然恢复的体力，并更新 <c>logic[4]</c>。
    /// 保留不足一个周期的余数，满上限时将 <c>logic[4]</c> 归零停止计时。
    /// </summary>
    public static SettleResult Settle(OrderedMap data, long nowSec, int intervalSeconds = DefaultRecoverSeconds)
    {
        MigrateLegacySignCountIfNeeded(data);

        var interval = Math.Max(1, intervalSeconds);
        var props = data.Map("props");
        var level = Math.Clamp((int)props.Int(PlayerState.Key(Consts.P_LEVEL), ActorLevelTable.MinLevel),
            ActorLevelTable.MinLevel, ActorLevelTable.MaxLevel);
        var maxEnergy = ActorLevelTable.GetMaxEnergy(level);
        var cur = PlayerState.ItemCount(data, ActorLevelTable.ItemStamina);

        var logic = data.Map("logic");
        var timerKey = PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME);
        var hasTimerKey = logic.ContainsKey(timerKey);
        var anchor = logic.Int(timerKey, 0L);

        // 防御：未迁移且小于阈值的小数不应被当成 1970 年时间戳瞬间回满
        if (anchor > 0 && anchor < LegacySignCountThreshold && nowSec >= LegacySignCountThreshold)
            anchor = 0L;

        if (cur >= maxEnergy)
        {
            var changed = anchor != 0L;
            if (changed) logic[timerKey] = 0L;
            return new SettleResult(0L, changed, 0L, cur, maxEnergy);
        }

        // cur < maxEnergy
        if (anchor <= 0L)
        {
            logic[timerKey] = nowSec;
            return new SettleResult(0L, true, nowSec, cur, maxEnergy);
        }

        if (nowSec < anchor)
        {
            // 时钟回拨时自愈 anchor，防止体力恢复永久冻结
            logic[timerKey] = nowSec;
            return new SettleResult(0L, true, nowSec, cur, maxEnergy);
        }

        if (nowSec == anchor)
        {
            return new SettleResult(0L, !hasTimerKey, anchor, cur, maxEnergy);
        }

        var elapsed = nowSec - anchor;
        var ticks = elapsed / interval;
        if (ticks <= 0)
            return new SettleResult(0L, false, anchor, cur, maxEnergy);

        var room = maxEnergy - cur;
        var gained = Math.Min(room, ticks);
        PlayerState.AddItem(data, ActorLevelTable.ItemStamina, gained);
        var newCur = cur + gained;

        long nextAnchor;
        if (newCur >= maxEnergy)
            nextAnchor = 0L;
        else
            nextAnchor = anchor + gained * interval;

        logic[timerKey] = nextAnchor;
        return new SettleResult(gained, true, nextAnchor, newCur, maxEnergy);
    }

    /// <summary>
    /// 在主动消耗或外部补充体力（吃药、钻石购买、升级送体、签到/邮件领取）或升级改变上限后，
    /// 同步 <c>logic[4]</c>：达到/超出上限时归零停止，跌破上限且尚未计时时从 <paramref name="nowSec"/> 起算。
    /// </summary>
    public static bool SyncTimerAfterChange(OrderedMap data, long nowSec)
    {
        MigrateLegacySignCountIfNeeded(data);

        var props = data.Map("props");
        var level = Math.Clamp((int)props.Int(PlayerState.Key(Consts.P_LEVEL), ActorLevelTable.MinLevel),
            ActorLevelTable.MinLevel, ActorLevelTable.MaxLevel);
        var maxEnergy = ActorLevelTable.GetMaxEnergy(level);
        var cur = PlayerState.ItemCount(data, ActorLevelTable.ItemStamina);

        var logic = data.Map("logic");
        var timerKey = PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME);
        var anchor = logic.Int(timerKey, 0L);

        if (cur >= maxEnergy)
        {
            if (anchor == 0L) return false;
            logic[timerKey] = 0L;
            return true;
        }

        if (anchor <= 0L || (anchor < LegacySignCountThreshold && nowSec >= LegacySignCountThreshold))
        {
            logic[timerKey] = nowSec;
            return true;
        }
        return false;
    }

    public static GachaEngine.Message BuildTimerDeltaMessage(long timerValue) =>
        new(15, Messages.BuildMid15(new OrderedMap
        {
            [PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME)] = timerValue
        }, isAll: 0));

    /// <summary>在 <c>mid=3</c> 心跳包中检查是否到了新的自然恢复整周期，到达则落盘并主动推送 <c>mid=12</c>+<c>mid=15</c>。</summary>
    public GachaEngine.Message[]? PollSessionFrames(Options options)
    {
        return StateAccess.Run<GachaEngine.Message[]?>(() =>
        {
            var data = _state.Data;
            if (!IsEnabled(options, data)) return null;

            var nowSec = _clock.UnixSeconds;
            var interval = IntervalSeconds;

            // 快速路径：先检查是否完全满体且无需迁移/停止，避免每次心跳多余改写
            var props = data.Map("props");
            var level = Math.Clamp((int)props.Int(PlayerState.Key(Consts.P_LEVEL), ActorLevelTable.MinLevel),
                ActorLevelTable.MinLevel, ActorLevelTable.MaxLevel);
            var maxEnergy = ActorLevelTable.GetMaxEnergy(level);
            var cur = PlayerState.ItemCount(data, ActorLevelTable.ItemStamina);
            var logic = data.Map("logic");
            var anchor = logic.Int(PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME), 0L);

            if (cur < maxEnergy && anchor >= LegacySignCountThreshold && nowSec >= anchor && nowSec < anchor + interval)
                return null;

            var settled = Settle(data, nowSec, interval);
            if (!settled.Changed) return null;

            _state.SaveUnderLock();
            if (settled.Gained > 0)
            {
                return
                [
                    new(12, Messages.BuildMid12ForState(data)),
                    BuildTimerDeltaMessage(settled.TimerValue)
                ];
            }
            return [BuildTimerDeltaMessage(settled.TimerValue)];
        });
    }
}
