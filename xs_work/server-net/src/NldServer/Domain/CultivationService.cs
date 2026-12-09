using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

public sealed class CultivationService(CultivationConfig config, IClock? clock = null, ShopConfig? shopConfig = null, IMailSink? mail = null)
{
    private readonly IClock? _clock = clock;
    private readonly ShopConfig? _shopConfig = shopConfig;
    private readonly IMailSink? _mail = mail;
    public sealed record OpReply(int OpResult, GachaEngine.Message[] Frames, string LogLine);

    public OpReply UpgradeCharacter(PlayerState state, Messages.UpgradeCharacterRequest req, bool saveEnabled)
    {
        if (req.CharacterId == 0)
            return Error(14, Consts.OP_CHAR_NOT_EXIST, $"[char] upgrade rejected cid=0 type={req.UpgradeType}");

        if (!saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(14, 0, req.UpgradeType))],
                $"[char] upgrade no-save cid={req.CharacterId} type={req.UpgradeType} target={req.TargetLevel}");

        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var chars = data.Map("chars");
            var key = PlayerState.Key(req.CharacterId);
            if (!chars.ContainsKey(key))
                return Error(14, Consts.OP_CHAR_NOT_EXIST, $"[char] upgrade rejected missing cid={req.CharacterId}");

            var rec = PlayerState.NormalizeCharRecord(data, req.CharacterId, out var skills);
            var previousLevel = J.Int(rec[1]);
            var rc = req.UpgradeType switch
            {
                Consts.UT_LEVEL => ApplyLevelUpgrade(data, req.CharacterId, req.TargetLevel, rec),
                Consts.UT_BREAK => ApplyBreakUpgrade(data, req.CharacterId, req.TargetLevel, rec),
                Consts.UT_ULTRASKILL => ApplySkillUpgrade(data, req.CharacterId, req.SkillIndex, req.TargetLevel, skills),
                Consts.UT_AWAKE => ApplyAwakeUpgrade(data, req.CharacterId, req.TargetLevel, rec),
                _ => Consts.OP_CHAR_UPGRADE_TYPE_ERROR
            };

            if (rc != 0)
                return Error(14, rc, $"[char] upgrade rejected cid={req.CharacterId} type={req.UpgradeType} target={req.TargetLevel} skill={req.SkillIndex} rc={rc}");

            chars[key] = rec.ToList();
            // 角色养成事件：升级按级差、突破/觉醒/技能各 +1，宝箱里的「角色等级/突破」类成就靠它推进。
            var tracker = new TaskTracker();
            var fullSync = false;
            if (TaskService.IsActive(data))
            {
                fullSync = SyncActiveTasks(data, tracker);
                switch (req.UpgradeType)
                {
                    case Consts.UT_LEVEL: tracker.OnCharacterLevelUp(data, Math.Max(1, req.TargetLevel - previousLevel)); break;
                    case Consts.UT_BREAK: tracker.OnCharacterBreak(data); break;
                    case Consts.UT_AWAKE: tracker.OnCharacterAwaken(data); break;
                    case Consts.UT_ULTRASKILL: tracker.OnCharacterSkillLevelUp(data); break;
                }
                TaskService.EvaluateAll(data, tracker);
            }
            state.SaveUnderLock();

            var frames = new List<GachaEngine.Message>
            {
                new(13, Messages.BuildMid13(chars, Vehicles(data), 0, [req.CharacterId])),
                new(12, Messages.BuildMid12ForState(data))
            };
            ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);
            frames.Add(new(10, Messages.BuildMid10(14, 0, req.UpgradeType)));
            return new(0, frames.ToArray(), $"[char] cid={req.CharacterId} type={req.UpgradeType} target={req.TargetLevel} skill={req.SkillIndex} (saved)");
        });
    }

    public OpReply UseItem(PlayerState state, Messages.UseItemRequest req, bool saveEnabled)
    {
        if (req.Count <= 0)
            return Error(28, Consts.OP_ITEM_USE_COUNT_ERROR, $"[use_item] rejected invalid count={req.Count} id={req.Id}");

        if (!saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(28))], $"[use_item] no-save id={req.Id} count={req.Count} param={req.Param}");

        return StateAccess.Run(() =>
        {
            var data = state.Data;
            // 勋章必须先拦：它们是 Type=8 的装备类道具，param 是槽位号（1..20），
            // 绝不能掉进下面的「非严格模式」兜底——那条分支会把勋章当消耗品扣掉，
            // 而官方语义是「装备不消耗」。
            if (TaskCfg.IsMedal(req.Id))
                return ApplyMedalEquip(state, data, req.Id, req.Param);

            if (config.GetSkinItemTarget(req.Id) is { } skin)
                return ApplySkinEquip(state, data, req.Id, skin);

            if (config.GetSelectableBox(req.Id) is { } box)
                return ApplySelectableBox(state, data, req.Id, req.Param, req.Count, req.IsPushItemList, box);

            // 固定/组合奖励宝箱（如 1220101..1220104 考核/技能材料组合包，Type=5, StorageType=2, Param1=2）
            if (_shopConfig?.GetItem(req.Id) is { Type: 5, StorageType: 2, Param1: 2 } chest &&
                _shopConfig.GetRewards(chest.Param2) is { Count: > 0 } chestRewards)
                return ApplyFixedRewardChest(state, data, req.Id, req.Count, req.IsPushItemList, chestRewards);

            // 好感送礼：判定依据是「param 是一个已拥有的角色」（或非体力道具的好感礼物）。
            // 道具 7（淡海糖果）在部分配置里同时标了好感与体力：param != 0 走送礼，param == 0 走体力恢复。
            var favorExp = config.GetFavorItemExp(req.Id);
            var hasStaminaRestore = config.GetStaminaRestore(req.Id) is not null;
            if ((favorExp > 0 && (req.Param != 0 || !hasStaminaRestore))
                || (!config.Strict && req.Param != 0 && data.Map("chars").ContainsKey(PlayerState.Key(req.Param))))
                return ApplyFavorGift(state, data, req.Id, req.Count, req.Param, favorExp > 0 ? favorExp : 100L);

            // 精力道具（军用单兵口粮 / 淡海糖果）：补回指挥点数 items[4]，并推进 EV=17。
            if (config.GetStaminaRestore(req.Id) is { } restore)
                return ApplyStaminaItem(state, data, req.Id, req.Count, restore);

            // 直接兑换类消耗品（DataItem: Type=5, Param1=1 ItemUseType.ItemExchange，如信用点 11 -> 打口磁带 2，1:1）。
            // 须位于 GetStaminaRestore 之后，保证道具 8（同为 Type=5, Param1=1 -> 4x100）继续走体力恢复链推进 EV=17。
            if (ResolveItemExchangeUse(req.Id) is { } exchangeUse)
                return ApplyItemExchangeUse(state, data, req.Id, req.Count, req.IsPushItemList, exchangeUse.TargetId, exchangeUse.PerUnit);

            if (!config.Strict)
            {
                if (!PlayerState.TryConsumeItem(data, req.Id, req.Count))
                    return Error(28, Consts.OP_ITEM_NOT_ENOUGH, $"[use_item] fallback item {req.Id} x{req.Count} not enough");
                if (req.Param != 0) PlayerState.AddItem(data, req.Param, req.Count);
                state.SaveUnderLock();
                return new(0, [new(12, Messages.BuildMid12ForState(data)), new(10, Messages.BuildMid10(28))],
                    $"[use_item] fallback id={req.Id} x{req.Count} -> param={req.Param}");
            }

            return Error(28, Consts.OP_ITEM_CFG_NOT_EXIST, $"[use_item] unsupported id={req.Id} count={req.Count} param={req.Param}");
        });
    }

    public OpReply UseItems(PlayerState state, Messages.UseItemsRequest req, bool saveEnabled)
    {
        // Client MSG_G_Clt_OpResult only dispatches ItemSource=15 reward modal + Event 299 (EN_UseItem) on MsgId=28; it has no case 145.
        const int successOpResultMsgId = 28;
        if (req.TargetIds.Length == 0 || req.TargetIds.Length != req.Counts.Length || req.Counts.Any(c => c <= 0))
            return Error(145, Consts.OP_ITEM_USE_PARAM_ERROR, $"[use_items] invalid arrays id={req.Id}");

        if (!saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(successOpResultMsgId))], $"[use_items] no-save id={req.Id}");

        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var box = config.GetSelectableBox(req.Id);
            if (config.Strict && box is null)
                return Error(145, Consts.OP_ITEM_CFG_NOT_EXIST, $"[use_items] unknown selectable box id={req.Id}");

            long totalConsume = 0;
            var grants = new List<(long Id, long Count)>(req.TargetIds.Length);
            for (var i = 0; i < req.TargetIds.Length; i++)
            {
                var targetId = req.TargetIds[i];
                var reqCount = req.Counts[i];
                long perUnit = 1;
                if (box is not null && !box.TryGetValue(targetId, out perUnit))
                    return Error(145, Consts.OP_ITEM_USE_PARAM_ERROR, $"[use_items] invalid choice {targetId} for box {req.Id}");
                totalConsume = checked(totalConsume + reqCount);
                grants.Add((targetId, checked(reqCount * perUnit)));
            }

            if (!PlayerState.TryConsumeItem(data, req.Id, totalConsume))
                return Error(145, Consts.OP_ITEM_NOT_ENOUGH, $"[use_items] insufficient box {req.Id} need={totalConsume}");

            var addedChars = new List<long>();
            var rewards = new List<(long Id, long Count)>();
            foreach (var (tid, qty) in grants)
            {
                ApplyBoxGrant(data, tid, qty, out var addedCid, rewards);
                if (addedCid != 0) addedChars.Add(addedCid);
            }

            state.SaveUnderLock();
            var frames = new List<GachaEngine.Message>();
            if (addedChars.Count > 0) frames.Add(new(13, Messages.BuildMid13(data.Map("chars"), Vehicles(data), 0, addedChars.ToArray())));
            if (req.IsPushItemList && rewards.Count > 0)
                frames.Add(new(23, Messages.BuildMid23(15, req.Id, rewards.Select(r => r.Id).ToArray(), rewards.Select(r => r.Count).ToArray())));
            frames.Add(new(12, Messages.BuildMid12ForState(data)));
            frames.Add(new(10, Messages.BuildMid10(successOpResultMsgId)));
            return new(0, frames.ToArray(), $"[use_items] box={req.Id} consumed={totalConsume} targets=[{string.Join(", ", grants.Select(g => $"{g.Id}x{g.Count}"))}]");
        });
    }

    public OpReply ExchangeItem(PlayerState state, Messages.ExchangeItemRequest req, bool saveEnabled)
    {
        if (req.Count <= 0)
            return Error(58, Consts.OP_ITEM_EXCHANGE_PARAM_ERROR, $"[exchange] invalid count={req.Count}");

        if (!saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(58))], $"[exchange] no-save id={req.Id} count={req.Count} target={req.TargetId}");

        return StateAccess.Run(() =>
        {
            var data = state.Data;
            // 钻石购买指挥点数（mid=58, id=2 -> targetId=4）：按 actorcfg_energypointpurchase
            // 的阶梯价格计价，并受每日 5 次上限约束（logic[13]）。必须放在通用兑换之前，
            // 否则会被严格模式的「不支持的道具对」拒掉。
            if (req.Id == ActorLevelTable.ItemDiamond && req.TargetId == ActorLevelTable.ItemStamina)
                return ApplyEnergyPurchase(state, data, req.Count);

            if (config.GetSkinBuyRule(req.Id, req.TargetId) is { } skinRule)
            {
                if (req.Count != 1)
                    return Error(58, Consts.OP_ITEM_EXCHANGE_PARAM_ERROR, $"[exchange] skin buy count must be 1, got {req.Count}");
                if (PlayerState.ItemCount(data, skinRule.SkinItemId) >= 1)
                    return Error(58, Consts.OP_ITEM_EXCHANGE_PARAM_ERROR, $"[exchange] skin {skinRule.SkinItemId} already owned");
                var cost = skinRule.CostCount;
                if (!PlayerState.TryConsumeItem(data, req.Id, cost))
                    return Error(58, Consts.OP_ITEM_NOT_ENOUGH, $"[exchange] insufficient skin currency {req.Id} need={cost}");
                PlayerState.AddItem(data, skinRule.SkinItemId, 1L);
                state.SaveUnderLock();
                return new(0, [new(12, Messages.BuildMid12ForState(data)), new(10, Messages.BuildMid10(58))],
                    $"[exchange] skin bought item={skinRule.SkinItemId} cost={req.Id}x{cost}");
            }

            long rate = 1;
            if (config.GetExchangeRate(req.Id, req.TargetId) is { } cfgRate) rate = cfgRate;
            else if (req.Id == 11 && req.TargetId == ActorLevelTable.ItemDiamond) rate = 1;
            else if (config.Strict)
                return Error(58, Consts.OP_ITEM_EXCHANGE_PARAM_ERROR, $"[exchange] unsupported pair src={req.Id} target={req.TargetId}");

            if (PlayerState.ItemCount(data, req.Id) < req.Count)
                return Error(58, Consts.OP_ITEM_NOT_ENOUGH, $"[exchange] insufficient src {req.Id} need={req.Count}");
            var tracker = new TaskTracker();
            var trackTasks = TaskService.IsActive(data);
            var fullSync = trackTasks && SyncActiveTasks(data, tracker);
            if (!ItemLedger.ConsumeItem(data, req.Id, req.Count, track: trackTasks, tracker: tracker))
                return Error(58, Consts.OP_ITEM_NOT_ENOUGH, $"[exchange] insufficient src {req.Id} need={req.Count}");
            var gained = checked(req.Count * rate);
            ItemLedger.AddItem(data, req.TargetId, gained, track: trackTasks, tracker: tracker);
            if (trackTasks) TaskService.EvaluateAll(data, tracker);
            state.SaveUnderLock();
            var exFrames = new List<GachaEngine.Message>
            {
                new(12, Messages.BuildMid12ForState(data))
            };
            ShopService.AppendTaskDeltaFrame(exFrames, data, tracker, fullSync);
            exFrames.Add(new(10, Messages.BuildMid10(58)));
            return new(0, exFrames.ToArray(),
                $"[exchange] {req.Id}x{req.Count} -> {req.TargetId}x{gained}");
        });
    }

    /// <summary>
    /// 拆解结业证书（<c>mid=169 Clt_G_DisassembleItem</c>）：按 <c>DataItem.DisassembleParam</c>
    /// 将指定角色结业证书（<c>101xxx</c>）转换为星空纪念币（<c>118</c>），推 <c>mid=23(src=58)</c>、<c>mid=12</c> 与 <c>mid=10</c>。
    /// </summary>
    public OpReply DisassembleItem(PlayerState state, Messages.DisassembleItemRequest req, bool saveEnabled)
    {
        if (req.Count <= 0)
            return Error(169, Consts.OP_ITEM_USE_COUNT_ERROR, $"[disassemble] invalid count={req.Count}");

        if (!saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(169))], $"[disassemble] no-save id={req.Id} count={req.Count}");

        return StateAccess.Run(() =>
        {
            var rule = config.GetDisassembleRule(req.Id);
            if (rule is null || rule.Id <= 0 || rule.Count <= 0)
                return Error(169, Consts.OP_ITEM_CFG_NOT_EXIST, $"[disassemble] item {req.Id} has no disassemble rule");

            var data = state.Data;
            var tracker = new TaskTracker();
            var trackTasks = TaskService.IsActive(data);
            var fullSync = trackTasks && SyncActiveTasks(data, tracker);
            if (!ItemLedger.ConsumeItem(data, req.Id, req.Count, track: trackTasks, tracker: tracker))
                return Error(169, Consts.OP_ITEM_NOT_ENOUGH, $"[disassemble] insufficient item {req.Id} need={req.Count}");

            var gained = checked(req.Count * rule.Count);
            ItemLedger.AddItem(data, rule.Id, gained, track: trackTasks, tracker: tracker);
            if (trackTasks) TaskService.EvaluateAll(data, tracker);
            state.SaveUnderLock();

            var frames = new List<GachaEngine.Message>
            {
                new(23, Messages.BuildMid23(Consts.SRC_DISASSEMBLE_ITEM, req.Id, [rule.Id], [gained])),
                new(12, Messages.BuildMid12ForState(data))
            };
            ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);
            frames.Add(new(10, Messages.BuildMid10(169)));
            return new(0, frames.ToArray(), $"[disassemble] {req.Id}x{req.Count} -> {rule.Id}x{gained}");
        });
    }

    public OpReply CheckCharacter(PlayerState state, long cid, bool saveEnabled)
    {
        if (cid == 0 || !saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(87))], $"[check_char] ack cid={cid}");

        return StateAccess.Run<OpReply>(() =>
        {
            var data = state.Data;
            var chars = data.Map("chars");
            var key = PlayerState.Key(cid);
            if (!chars.ContainsKey(key))
                return new(0, [new(10, Messages.BuildMid10(87))], $"[check_char] unknown cid={cid} ack");

            var rec = PlayerState.NormalizeCharRecord(data, cid, out _);
            rec[8] = 1L;
            chars[key] = rec.ToList();
            state.SaveUnderLock();
            return new(0, [new(13, Messages.BuildMid13(chars, Vehicles(data), 0, [cid])), new(10, Messages.BuildMid10(87))],
                $"[check_char] cid={cid} marked checked");
        });
    }

    /// <summary>
    /// 勋章装备 / 卸下（<c>mid=28</c>，<c>param</c> 即槽位号 1..20；0 表示卸下）。
    /// <para>
    /// 官方语义是「装备不消耗」：勋章数量一进一出必须不变，只是把它登记到某个槽位。
    /// 装到已被占用的槽位时，原主人被挤下来（而不是两枚同时占一个格子）。
    /// </para>
    /// </summary>
    private OpReply ApplyMedalEquip(PlayerState state, OrderedMap data, long itemId, long pos)
    {
        if (PlayerState.ItemCount(data, itemId) < 1)
            return Error(28, Consts.OP_ITEM_NOT_ENOUGH, $"[medal] unowned medal {itemId}");

        var tracker = new TaskTracker();
        var fullSync = false;
        if (pos > 0)
        {
            if (pos > 20) return Error(28, Consts.OP_ITEM_USE_PARAM_ERROR, $"[medal] slot {pos} out of range");
            if (TaskService.IsActive(data))
                fullSync = SyncActiveTasks(data, tracker);
            ItemLedger.SetMedalPos(data, itemId, pos);
            if (TaskService.IsActive(data))
            {
                tracker.OnMedalEquipped(data);
                TaskService.EvaluateAll(data, tracker);
            }
        }
        else ItemLedger.SetMedalPos(data, itemId, 0);

        state.SaveUnderLock();
        var frames = new List<GachaEngine.Message>
        {
            new(12, Messages.BuildMid12ForState(data))
        };
        ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);
        frames.Add(new(10, Messages.BuildMid10(28)));
        return new(0, frames.ToArray(),
            $"[medal] item={itemId} slot={pos} (count stays {PlayerState.ItemCount(data, itemId)})");
    }

    /// <summary>
    /// 精力道具：按 <c>config.GetStaminaRestore</c> 的每单位恢复量补指挥点数，并推进 <c>EV=17</c>。
    /// 每日任务 <c>5010003</c>（「使用任意道具补充指挥点数」）就靠这条链。
    /// </summary>
    private OpReply ApplyStaminaItem(PlayerState state, OrderedMap data, long itemId, long count, long perUnit)
    {
        if (!PlayerState.TryConsumeItem(data, itemId, count))
            return Error(28, Consts.OP_ITEM_NOT_ENOUGH, $"[stamina-item] insufficient {itemId} x{count}");

        var interval = Math.Max(1, _shopConfig?.Global.EnergyRecoverSeconds ?? EnergyService.DefaultRecoverSeconds);
        var energyChanged = false;
        if (_clock is not null)
            energyChanged = EnergyService.Settle(data, _clock.UnixSeconds, interval).Changed;

        var restored = checked(count * perUnit);
        var tracker = new TaskTracker();
        var fullSync = SyncActiveTasks(data, tracker);
        PlayerState.AddItem(data, ActorLevelTable.ItemStamina, restored);
        if (_clock is not null)
            energyChanged |= EnergyService.SyncTimerAfterChange(data, _clock.UnixSeconds);
        if (TaskService.IsActive(data))
        {
            tracker.OnStaminaRestored(data, restored);
            TaskService.EvaluateAll(data, tracker);
        }
        state.SaveUnderLock();

        var frames = new List<GachaEngine.Message>
        {
            new(23, Messages.BuildMid23(Consts.SRC_SIGN, itemId, [ActorLevelTable.ItemStamina], [restored])),
            new(12, Messages.BuildMid12ForState(data))
        };
        if (energyChanged)
            frames.Add(EnergyService.BuildTimerDeltaMessage(data.Map("logic").Int(PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME))));
        ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);
        frames.Add(new(10, Messages.BuildMid10(28)));
        return new(0, frames.ToArray(), $"[stamina-item] {itemId} x{count} -> +{restored} stamina");
    }

    private (long TargetId, long PerUnit)? ResolveItemExchangeUse(long itemId)
    {
        if (_shopConfig?.GetItem(itemId) is { Type: 5, Param1: 1, Param2: > 0, Param3: > 0 } itemDef &&
            itemDef.Param2 != ActorLevelTable.ItemActorExp)
            return (itemDef.Param2, itemDef.Param3);

        var creditId = _shopConfig?.Global.CreditId ?? 11L;
        if (itemId == creditId)
            return (ActorLevelTable.ItemDiamond, 1L);

        return null;
    }

    /// <summary>
    /// 直接兑换类消耗品（<c>mid=28</c>，<c>DataItem.Type=5, Param1=1 ItemUseType.ItemExchange</c>）：
    /// 扣除 <paramref name="itemId"/> 后按 <paramref name="perUnit"/> 倍率发放 <paramref name="targetId"/>（如信用点 <c>11</c> 1:1 兑打口磁带 <c>2</c>）。
    /// </summary>
    private OpReply ApplyItemExchangeUse(
        PlayerState state,
        OrderedMap data,
        long itemId,
        long count,
        bool isPushItemList,
        long targetId,
        long perUnit)
    {
        if (perUnit <= 0 || count > long.MaxValue / perUnit)
            return Error(28, Consts.OP_ITEM_USE_COUNT_ERROR,
                $"[use_item] exchange count overflow id={itemId} count={count} perUnit={perUnit}");

        if (ItemLedger.Count(data, itemId) < count)
            return Error(28, Consts.OP_ITEM_NOT_ENOUGH, $"[use_item] insufficient {itemId} x{count}");

        var gained = count * perUnit;
        var tracker = new TaskTracker();
        var trackTasks = TaskService.IsActive(data);
        var fullSync = trackTasks && SyncActiveTasks(data, tracker);
        if (!ItemLedger.ConsumeItem(data, itemId, count, track: trackTasks, tracker: tracker))
            return Error(28, Consts.OP_ITEM_NOT_ENOUGH, $"[use_item] insufficient {itemId} x{count}");

        ItemLedger.AddItem(data, targetId, gained, track: trackTasks, tracker: tracker);
        if (trackTasks) TaskService.EvaluateAll(data, tracker);
        state.SaveUnderLock();

        var frames = new List<GachaEngine.Message>();
        if (isPushItemList && gained > 0)
            frames.Add(new(23, Messages.BuildMid23(Consts.SRC_USE_ITEM, itemId, [targetId], [gained])));
        frames.Add(new(12, Messages.BuildMid12ForState(data)));
        ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);
        frames.Add(new(10, Messages.BuildMid10(28)));
        return new(0, frames.ToArray(), $"[use_item] exchange {itemId}x{count} -> {targetId}x{gained}");
    }

    /// <summary>
    /// 钻石购买指挥点数（<c>mid=58</c>）。阶梯价来自 <c>actorcfg_energypointpurchase</c>：
    /// <c>[20, 40, 60, 100, 150]</c> 钻，每次 +50 体力，每天最多 5 次。
    /// <para>
    /// 已购次数记在 <c>logic[13]</c>，与每日任务共用同一套 <c>05:00 UTC+8</c> 换日口径，
    /// 所以买体力前要先做一次惰性跨日检查，否则跨天第一单会被算成第 6 次。
    /// </para>
    /// </summary>
    private OpReply ApplyEnergyPurchase(PlayerState state, OrderedMap data, long count)
    {
        const int dailyLimit = 5;
        var tracker = new TaskTracker();
        var trackTasks = TaskService.IsActive(data);
        var fullSync = trackTasks && SyncActiveTasks(data, tracker);

        var logic = data.Map("logic");
        var bought = (int)logic.Int("13");
        if (count > dailyLimit - bought)
        {
            if (fullSync) state.SaveUnderLock();
            return Error(58, Consts.OP_EXCHANGE_STAMINA_LIMIT,
                $"[buy-energy] rejected bought={bought} request={count} limit={dailyLimit}");
        }

        long totalDiamond = 0, totalEnergy = 0;
        for (var i = 0; i < count; i++)
        {
            var step = bought + i + 1;
            if (!TaskCfg.EnergyPurchases.TryGetValue(step, out var row))
            {
                if (fullSync) state.SaveUnderLock();
                return Error(58, Consts.OP_ITEM_EXCHANGE_PARAM_ERROR, $"[buy-energy] missing ladder step={step}");
            }
            totalDiamond += row.Price;
            totalEnergy += row.EnergyPointGet;
        }

        if (!ItemLedger.ConsumeItem(data, ActorLevelTable.ItemDiamond, totalDiamond, track: trackTasks, tracker: tracker))
        {
            if (fullSync) state.SaveUnderLock();
            return Error(58, Consts.OP_ITEM_NOT_ENOUGH, $"[buy-energy] insufficient diamond need={totalDiamond}");
        }

        var interval = Math.Max(1, _shopConfig?.Global.EnergyRecoverSeconds ?? EnergyService.DefaultRecoverSeconds);
        var energyChanged = false;
        if (_clock is not null)
            energyChanged = EnergyService.Settle(data, _clock.UnixSeconds, interval).Changed;

        PlayerState.AddItem(data, ActorLevelTable.ItemStamina, totalEnergy);
        if (_clock is not null)
            energyChanged |= EnergyService.SyncTimerAfterChange(data, _clock.UnixSeconds);
        logic["13"] = bought + count;

        if (trackTasks)
        {
            tracker.OnStaminaRestored(data, totalEnergy);
            TaskService.EvaluateAll(data, tracker);
        }
        state.SaveUnderLock();

        var logicDelta = new OrderedMap { ["13"] = bought + count };
        if (energyChanged)
            logicDelta[PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME)] =
                logic.Int(PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME));

        var frames = new List<GachaEngine.Message>
        {
            new(23, Messages.BuildMid23(Consts.SRC_SIGN, ActorLevelTable.ItemDiamond,
                [ActorLevelTable.ItemStamina], [totalEnergy])),
            new(12, Messages.BuildMid12ForState(data)),
            new(15, Messages.BuildMid15(logicDelta, isAll: 0))
        };
        ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);
        frames.Add(new(10, Messages.BuildMid10(58)));
        return new(0, frames.ToArray(),
            $"[buy-energy] count={count} diamond={totalDiamond} -> +{totalEnergy} stamina, daily {bought}->{bought + count}/{dailyLimit}");
    }

    private bool SyncActiveTasks(OrderedMap data, TaskTracker tracker)
    {
        if (!TaskService.IsActive(data)) return false;
        var now = _clock?.UtcNow ?? DateTimeOffset.UtcNow;
        return TaskService.EnsureSynced(data, _mail, now, now.ToUnixTimeSeconds(), tracker, evaluate: false).FullSyncNeeded;
    }

    private DateTimeOffset _clockFor(PlayerState state) => _clock?.UtcNow ?? DateTimeOffset.UtcNow;

    private int ApplyLevelUpgrade(OrderedMap data, long cid, long target, object?[] rec)
    {
        var oldLevel = (int)J.Int(rec[1]);
        var oldExp = J.Int(rec[0]);
        var oldBreak = (int)J.Int(rec[2]);
        var commanderLevel = (int)(data.Map("props").ContainsKey("8") ? data.Map("props").Int("8") : ActorLevelTable.MinLevel);
        var actorLimit = Math.Clamp(commanderLevel + config.CharacterLevelOffset, ActorLevelTable.MinLevel, config.CharacterMaxLevel);

        if (oldLevel >= config.CharacterMaxLevel || target > config.CharacterMaxLevel)
            return Consts.OP_CHAR_LEVEL_FULL;
        if (target > actorLimit)
            return config.Strict ? Consts.OP_CHAR_LEVEL_GT_ACTOR : 1;
        if (target <= oldLevel)
            return Consts.OP_CHAR_UPGRADE_LEVEL_PARAM_ERROR;
        if (config.GetBreakRule(cid, oldBreak) is { } brk && target > brk.LevelLimit)
            return Consts.OP_CHAR_LEVEL_INVALID;

        if (config.Strict)
        {
            long needExp = 0, needGold = 0;
            for (var lv = oldLevel + 1; lv <= (int)target; lv++)
            {
                var step = config.GetLevelStep(cid, lv);
                if (step is null) return Consts.OP_CHAR_UPGRADE_LEVEL_PARAM_ERROR;
                needExp += step.Exp;
                needGold += step.Gold;
            }
            needExp = Math.Max(0L, needExp - oldExp);
            var costs = new List<CultivationConfig.ItemCount>();
            if (needExp > 0) costs.Add(new(config.HeroExpItemId, needExp));
            if (needGold > 0) costs.Add(new(config.GoldItemId, needGold));
            if (!TryConsumeCosts(data, costs))
                return Consts.OP_CHAR_UPGRADE_LEVEL_ITEM_NOT_ENOUGH;
        }

        rec[0] = 0L;
        rec[1] = target;
        return 0;
    }

    private int ApplyBreakUpgrade(OrderedMap data, long cid, long target, object?[] rec)
    {
        var oldBreak = (int)J.Int(rec[2]);
        var oldLevel = (int)J.Int(rec[1]);
        var maxBreak = config.GetMaxBreakLevel(cid);
        if (target != oldBreak + 1 || target > maxBreak)
            return Consts.OP_CHAR_BREAK_INVALID;

        if (config.Strict)
        {
            if (config.GetBreakRule(cid, oldBreak) is { } prev && oldLevel < prev.LevelLimit)
                return Consts.OP_CHAR_LEVEL_INVALID;
            var next = config.GetBreakRule(cid, (int)target);
            if (next is null) return Consts.OP_CHAR_BREAK_CFG_ERROR;
            if (!TryConsumeCosts(data, next.Cost))
                return Consts.OP_CHAR_UPGRADE_ITEM_NOT_ENOUGH;
        }

        rec[2] = target;
        return 0;
    }

    private int ApplySkillUpgrade(OrderedMap data, long cid, int skillIndex, long target, List<object?> skills)
    {
        if (skillIndex is < 0 or > 2)
            return Consts.OP_CHAR_UPGRADE_TYPE_ERROR;
        var oldSkill = J.Int(skills[skillIndex]);
        var maxSkill = config.GetMaxSkillLevel(cid, skillIndex);
        if (target != oldSkill + 1 || target > maxSkill)
            return Consts.OP_CHAR_UPGRADE_LEVEL_PARAM_ERROR;

        if (config.Strict)
        {
            var cost = config.GetSkillCost(cid, skillIndex, (int)target);
            if (cost is null) return Consts.OP_CHAR_UPGRADE_TYPE_ERROR;
            if (!TryConsumeCosts(data, cost))
                return Consts.OP_CHAR_UPGRADE_ITEM_NOT_ENOUGH;
        }

        skills[skillIndex] = target;
        return 0;
    }

    private int ApplyAwakeUpgrade(OrderedMap data, long cid, long target, object?[] rec)
    {
        var oldAwake = (int)J.Int(rec[3]);
        var maxAwake = config.GetMaxAwakeLevel(cid);
        if (target != oldAwake + 1 || target > maxAwake)
            return Consts.OP_CHAR_AWAKE_INVALID;

        if (config.Strict)
        {
            var cost = config.GetAwakeCost(cid, (int)target);
            if (cost is null) return Consts.OP_CHAR_AWAKE_INVALID;
            if (!TryConsumeCosts(data, cost))
                return Consts.OP_CHAR_UPGRADE_ITEM_NOT_ENOUGH;
        }

        rec[3] = target;
        return 0;
    }

    private OpReply ApplySkinEquip(PlayerState state, OrderedMap data, long skinItemId, CultivationConfig.SkinTarget skin)
    {
        var chars = data.Map("chars");
        var key = PlayerState.Key(skin.RoleId);
        if (!chars.ContainsKey(key))
            return Error(28, Consts.OP_CHAR_NOT_EXIST, $"[skin_equip] missing char {skin.RoleId}");
        if (PlayerState.ItemCount(data, skinItemId) < 1 && skin.SkinId != 1)
            return Error(28, Consts.OP_ITEM_NOT_ENOUGH, $"[skin_equip] unowned skin item {skinItemId}");

        var rec = PlayerState.NormalizeCharRecord(data, skin.RoleId, out _);
        rec[7] = skin.SkinId;
        chars[key] = rec.ToList();
        state.SaveUnderLock();
        return new(0, [new(13, Messages.BuildMid13(chars, Vehicles(data), 0, [skin.RoleId])), new(10, Messages.BuildMid10(28))],
            $"[skin_equip] cid={skin.RoleId} skinId={skin.SkinId} (item={skinItemId})");
    }

    private OpReply ApplySelectableBox(PlayerState state, OrderedMap data, long boxId, long targetId, long count, bool isPushItemlist,
        System.Collections.Frozen.FrozenDictionary<long, long> box)
    {
        if (!box.TryGetValue(targetId, out var perUnit))
            return Error(28, Consts.OP_ITEM_USE_PARAM_ERROR, $"[use_item] invalid choice {targetId} for box {boxId}");
        if (!PlayerState.TryConsumeItem(data, boxId, count))
            return Error(28, Consts.OP_ITEM_NOT_ENOUGH, $"[use_item] insufficient box {boxId} x{count}");

        var grantQty = checked(count * perUnit);
        var rewards = new List<(long Id, long Count)>();
        ApplyBoxGrant(data, targetId, grantQty, out var addedCid, rewards);
        state.SaveUnderLock();
        var frames = new List<GachaEngine.Message>();
        if (addedCid != 0) frames.Add(new(13, Messages.BuildMid13(data.Map("chars"), Vehicles(data), 0, [addedCid])));
        if (isPushItemlist && rewards.Count > 0)
            frames.Add(new(23, Messages.BuildMid23(15, boxId, rewards.Select(r => r.Id).ToArray(), rewards.Select(r => r.Count).ToArray())));
        frames.Add(new(12, Messages.BuildMid12ForState(data)));
        frames.Add(new(10, Messages.BuildMid10(28)));
        return new(0, frames.ToArray(),
            $"[use_item] box={boxId}x{count} -> {string.Join(", ", rewards.Select(r => $"{r.Id}x{r.Count}"))}");
    }

    private OpReply ApplyFixedRewardChest(
        PlayerState state,
        OrderedMap data,
        long chestId,
        long count,
        bool isPushItemList,
        IReadOnlyList<ShopConfig.RewardEntry> rewards)
    {
        var tracker = new TaskTracker();
        if (PlayerState.ItemCount(data, chestId) < count)
            return Error(28, Consts.OP_ITEM_NOT_ENOUGH, $"[use_item] insufficient chest {chestId} x{count}");

        var trackTasks = TaskService.IsActive(data);
        var fullSync = trackTasks && SyncActiveTasks(data, tracker);
        if (!ItemLedger.ConsumeItem(data, chestId, count, track: trackTasks, tracker: tracker))
            return Error(28, Consts.OP_ITEM_NOT_ENOUGH, $"[use_item] insufficient chest {chestId} x{count}");

        var nowSec = (_clock?.UtcNow ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        var grants = new List<(long Id, long Count)>();
        var addedChars = new List<long>();
        var addedVehicles = new List<byte[]>();
        var logicDelta = new OrderedMap();

        foreach (var entry in rewards)
        {
            var qty = checked(entry.MinCount * count);
            if (_shopConfig is not null)
            {
                var outcome = ShopService.GrantItemOrPack(data, _shopConfig, config, entry.ItemId, qty, nowSec, trackTasks ? tracker : null);
                grants.AddRange(outcome.DisplayRewards);
                foreach (var cid in outcome.AddedCharacters)
                    if (!addedChars.Contains(cid)) addedChars.Add(cid);
                addedVehicles.AddRange(outcome.AddedVehicles);
                foreach (var (k, v) in outcome.LogicDelta)
                    logicDelta[k] = v;
            }
            else
            {
                ItemLedger.AddItem(data, entry.ItemId, qty, track: trackTasks, tracker: tracker);
                grants.Add((entry.ItemId, qty));
            }
        }

        if (trackTasks) TaskService.EvaluateAll(data, tracker);
        state.SaveUnderLock();

        var merged = TaskService.Merge(grants);
        var frames = new List<GachaEngine.Message>();
        if (addedChars.Count > 0)
            frames.Add(new(13, Messages.BuildMid13(data.Map("chars"), Vehicles(data), 0, addedChars.ToArray())));
        if (addedVehicles.Count > 0)
            frames.Add(new(13, Messages.BuildMid13(new OrderedMap(), addedVehicles, isAll: 0)));
        if (isPushItemList && merged.Count > 0)
            frames.Add(new(23, Messages.BuildMid23(ShopService.SRC_USE_ITEM_CHEST, chestId,
                merged.Select(r => r.Id).ToArray(), merged.Select(r => r.Count).ToArray())));
        frames.Add(new(12, Messages.BuildMid12ForState(data)));
        if (logicDelta.Count > 0)
            frames.Add(new(15, Messages.BuildMid15(logicDelta, isAll: 0)));
        ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);
        frames.Add(new(10, Messages.BuildMid10(28)));
        return new(0, frames.ToArray(),
            $"[use_item] chest={chestId}x{count} -> [{string.Join(", ", merged.Select(g => $"{g.Id}x{g.Count}"))}]");
    }

    private OpReply ApplyFavorGift(PlayerState state, OrderedMap data, long itemId, long count, long roleId, long expPerItem)
    {
        var chars = data.Map("chars");
        var key = PlayerState.Key(roleId);
        if (roleId == 0 || !chars.ContainsKey(key))
            return Error(28, Consts.OP_CHAR_NOT_EXIST, $"[favor] missing char {roleId}");
        if (!PlayerState.TryConsumeItem(data, itemId, count))
            return Error(28, Consts.OP_ITEM_NOT_ENOUGH, $"[favor] insufficient gift {itemId} x{count}");

        GrantLikabilityExp(data, config, roleId, checked(count * expPerItem), out var levelUpRewards, out var level, out var exp);

        // 送礼推进 EV=23（按礼物总个数计），并让「好感等级」类成就同步刷新。
        var tracker = new TaskTracker();
        var fullSync = false;
        if (TaskService.IsActive(data))
        {
            fullSync = SyncActiveTasks(data, tracker);
            tracker.OnGift(data, count);
            TaskService.EvaluateAll(data, tracker);
        }
        state.SaveUnderLock();

        var frames = new List<GachaEngine.Message>();
        if (levelUpRewards.Count > 0)
        {
            var mergedLvRewards = TaskService.Merge(levelUpRewards);
            frames.Add(new(23, Messages.BuildMid23(Consts.SRC_LIKELY_LEVEL_UP, roleId,
                mergedLvRewards.Select(r => r.Id).ToArray(), mergedLvRewards.Select(r => r.Count).ToArray())));
        }
        frames.Add(new(12, Messages.BuildMid12ForState(data)));
        frames.Add(new(13, Messages.BuildMid13(chars, Vehicles(data), 0, [roleId])));
        ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);
        frames.Add(new(10, Messages.BuildMid10(28)));
        return new(0, frames.ToArray(), $"[favor] cid={roleId} gift={itemId}x{count} -> lv={level} exp={exp}");
    }

    /// <summary>
    /// 为指定拥有角色增加好感度经验并处理连续升级与好感等级奖励发放（送礼与关卡好感结算共用）。
    /// </summary>
    public static bool GrantLikabilityExp(
        OrderedMap data,
        CultivationConfig config,
        long roleId,
        long expGain,
        out List<(long Id, long Count)> levelUpRewards,
        out int finalLevel,
        out long finalExp)
    {
        levelUpRewards = [];
        finalLevel = 0;
        finalExp = 0;
        if (roleId <= 0 || expGain <= 0) return false;
        var chars = data.Map("chars");
        var key = PlayerState.Key(roleId);
        if (!chars.ContainsKey(key)) return false;

        var rec = PlayerState.NormalizeCharRecord(data, roleId, out _);
        var exp = checked(J.Int(rec[4]) + expGain);
        var level = (int)J.Int(rec[5]);
        var maxLevel = config.GetMaxLikabilityLevel(roleId);
        while (level < maxLevel)
        {
            var nextReq = config.GetLikabilityLevel(roleId, level + 1)?.ExpReq ?? 100L * (level + 1);
            if (nextReq <= 0 || exp < nextReq) break;
            exp -= nextReq;
            level++;
            if (config.GetLikabilityLevel(roleId, level)?.Rewards is { Length: > 0 } rewards)
            {
                foreach (var rew in rewards)
                {
                    if (config.GetSkinItemTarget(rew.Id) is not null)
                    {
                        if (PlayerState.ItemCount(data, rew.Id) == 0)
                        {
                            PlayerState.AddItem(data, rew.Id, rew.Count);
                            levelUpRewards.Add((rew.Id, rew.Count));
                        }
                    }
                    else
                    {
                        PlayerState.AddItem(data, rew.Id, rew.Count);
                        levelUpRewards.Add((rew.Id, rew.Count));
                    }
                }
            }
        }
        if (level >= maxLevel) { level = maxLevel; exp = 0; }
        rec[4] = exp;
        rec[5] = (long)level;
        chars[key] = rec.ToList();
        finalLevel = level;
        finalExp = exp;
        return true;
    }

    private void ApplyBoxGrant(OrderedMap data, long targetId, long qty, out long addedCharId, List<(long Id, long Count)> rewards)
    {
        addedCharId = 0;
        if (config.HasCharacter(targetId))
        {
            var granted = config.GrantCharacterCopies(
                data,
                targetId,
                qty,
                grantDefaultSkin: true,
                (itemId, count) => PlayerState.AddItem(data, itemId, count),
                out var unlockedNew);
            if (unlockedNew) addedCharId = targetId;
            rewards.AddRange(granted);
            return;
        }
        PlayerState.AddItem(data, targetId, qty);
        rewards.Add((targetId, qty));
    }

    private static bool TryConsumeCosts(OrderedMap data, IReadOnlyList<CultivationConfig.ItemCount> costs)
    {
        var totals = new Dictionary<long, long>();
        foreach (var cost in costs)
            if (cost.Count > 0) totals[cost.Id] = checked(totals.GetValueOrDefault(cost.Id) + cost.Count);
        foreach (var (id, need) in totals)
            if (PlayerState.ItemCount(data, id) < need) return false;
        foreach (var (id, need) in totals)
            PlayerState.TryConsumeItem(data, id, need);
        return true;
    }

    private static byte[] Vehicles(OrderedMap data) => Convert.FromHexString((string)(data.Get("vehicles") ?? ""));
    private static OpReply Error(int mid, int rc, string log) => new(rc, [new(10, Messages.BuildMid10(mid, rc))], log);
}
