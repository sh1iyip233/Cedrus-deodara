using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;

namespace NldServer.Proto;

/// <summary>
/// 官服新手教程的关卡结算奖励表。
/// <para>
/// 数据来源：<c>capture/official_tutorial_full.pcap</c>（2026-11-12 用户手动走完开场教学），
/// 由 <c>evidence/guide-audit/decode_settlement.py</c> 逐帧解出。
/// </para>
/// <para>
/// 官服每次结算下发 5 帧：<c>mid=23</c>(掉落) → <c>mid=23</c>(经验, src=1) →
/// <c>mid=12</c>(道具刷新) → <c>mid=18</c>(关卡星级) → <c>mid=10</c>(ack)。
/// 本网关此前只发 <c>mid=18</c> 与 <c>mid=10</c>，且只加 P+100，
/// 客户端因此看不到任何关卡奖励与经验。
/// </para>
/// 语义：
/// <list type="bullet">
/// <item><c>itemSource</c> 为空（0 缺省）= 关卡固定掉落；<c>itemSource=1</c> = 通关经验（以道具形式给 P）。</item>
/// <item>剧情节点（<c>3000xx</c>）只给体力，无固定掉落。</item>
/// </list>
/// </summary>
public static class TutorialReward
{
    public const long ITEM_P = 1;          // 通用货币 P
    public const long ITEM_DIAMOND = 2;    // 钻石 (DiamondItemId)
    public const long ITEM_CHA_EXP = 3;    // 作战记录 (Hero_Exp_Item)
    public const long ITEM_STAMINA = 4;    // 体力 (EnergyPointID)
    public const long ITEM_ACTOR_EXP = 1000; // 指挥官经验 (ValueItemType.ActorExp，不入背包)
    public const long ITEM_104101 = 104101;

    /// <summary>
    /// <c>G_Clt_ItemList.itemSource = 1</c>：官服用这一路单独下发「首通/通关额外奖励」，
    /// </summary>
    public const long SRC_EXP = 1;

    /// <summary>一次结算的完整奖励。</summary>
    /// <param name="Drops">固定掉落 [(itemId, count)]，对应 itemSource 缺省的 mid=23。</param>
    /// <param name="ExpItems">额外奖励 [(itemId, count)]，对应 itemSource=1 的 mid=23。</param>
    public readonly record struct Reward(long[] DropIds, long[] DropCounts, long[] ExpIds, long[] ExpCounts, string Note);

    public sealed record GrantResult(List<(long Id, long Count)> Granted, ActorExpGainResult? ActorExp)
    {
        public bool HasItemsChanged => Granted.Count > 0 || (ActorExp?.RewardEnergy ?? 0) > 0;
    }

    /// <summary>官服实测的每关奖励。关卡 id 不在表内时返回 null。</summary>
    public static Reward? For(long level) => level switch
    {
        // 战斗关：固定掉落 + 指挥官经验(1000) + 首通额外 P
        100001 => new([ITEM_P, ITEM_CHA_EXP, ITEM_ACTOR_EXP, ITEM_104101], [300, 1920, 200, 2], [ITEM_P], [6000], "教程战斗 1"),
        100002 => new([ITEM_P, ITEM_CHA_EXP, ITEM_ACTOR_EXP, ITEM_104101], [400, 1920, 200, 2], [ITEM_P], [6500], "教程战斗 2"),
        100003 => new([ITEM_P, ITEM_CHA_EXP, ITEM_ACTOR_EXP, ITEM_104101], [500, 1920, 200, 2], [ITEM_P], [7000], "教程战斗 3"),
        100004 => new([ITEM_P, ITEM_CHA_EXP, ITEM_ACTOR_EXP, ITEM_104101], [600, 1920, 200, 2], [ITEM_P], [7000], "教程战斗 4"),
        100005 => new([ITEM_P, ITEM_CHA_EXP, ITEM_ACTOR_EXP, ITEM_104101], [700, 1920, 200, 2], [ITEM_P], [7500], "教程战斗 5"),
        // 剧情节点：只给钻石 +20
        300001 or 300002 or 300003 or 300004 => new([], [], [ITEM_DIAMOND], [20], "教程剧情节点"),
        _ => null
    };

    /// <summary>
    /// 关卡结算奖励查询：优先返回教程实测表，表外关卡若在官方关卡表中有指挥官经验则补充 1000 经验（保留 P+100）。
    /// </summary>
    public static Reward? ForStage(long level)
    {
        if (For(level) is { } tutorial) return tutorial;
        var actorExp = ActorLevelTable.GetLevelExp(level);
        return actorExp > 0
            ? new([ITEM_P, ITEM_ACTOR_EXP], [100, actorExp], [], [], $"关卡 {level}")
            : null;
    }

    /// <summary>
    /// 构造 <c>G_Clt_ItemList</c>(mid=23)。
    /// <para>
    /// 官服实测（100003 结算）：
    /// <code>
    /// 固定掉落: 10 a38d06 1a07... 2207...  → f2=levelId(!), f3=ids, f4=counts
    /// 经验:     0801 10 a38d06 1a0101 2202d836 2801 → f1=1, f2=levelId, f3=ids, f4=counts, f5=1
    /// </code>
    /// <c>f2=sourceId</c> 是**关卡 id**，客户端据此把奖励关联到刚打完的关卡；
    /// 缺了它结算界面就认不出奖励归属。
    /// </para>
    /// </summary>
    /// <param name="source">f1 itemSource；固定掉落不写（proto3 缺省 0），经验写 1。</param>
    /// <param name="sourceId">f2 = 关卡 id。</param>
    public static byte[] BuildItemList(long? source, long sourceId, long[] ids, long[] counts, long index = 0)
    {
        var parts = new List<byte[]>();
        if (source is { } s && s != 0) parts.Add(Wire.Vi(1, unchecked((ulong)s)));
        if (sourceId != 0) parts.Add(Wire.Vi(2, unchecked((ulong)sourceId)));
        if (ids.Length > 0) parts.Add(Wire.Ld(3, Wire.Pack(ids.Select(x => unchecked((ulong)x)))));
        if (counts.Length > 0) parts.Add(Wire.Ld(4, Wire.Pack(counts.Select(x => unchecked((ulong)x)))));
        if (index != 0) parts.Add(Wire.Vi(5, unchecked((ulong)index)));
        return Wire.Cat(parts);
    }

    /// <summary>
    /// 构造 <c>mid=186</c>：**关卡结算界面**的数据源。
    /// <para>
    /// 官服实测（<c>decode_mid186.py</c>）结构：
    /// <code>
    /// f1 = guid
    /// f3(重复) = 结算条目
    ///     固定掉落条目: { f2=levelId, f3=itemIds(packed), f4=counts(packed) }
    ///     经验条目:     { f1=1, f2=levelId, f3=itemIds(packed), f4=counts(packed), f5=1 }
    /// </code>
    /// 剧情节点只有一条（体力）。不发这一帧客户端就**不会弹出结算界面**，直接回章节列表。
    /// </para>
    /// </summary>
    public static byte[] BuildMid186(string guid, long level, Reward reward)
    {
        var parts = new List<byte[]>();
        parts.Add(Wire.Ld(1, Utf8.Encode(guid)));
        if (reward.DropIds.Length > 0)
            parts.Add(Wire.Ld(3, Wire.Cat(
                Wire.Vi(2, unchecked((ulong)level)),
                Wire.Ld(3, Wire.Pack(reward.DropIds.Select(x => unchecked((ulong)x)))),
                Wire.Ld(4, Wire.Pack(reward.DropCounts.Select(x => unchecked((ulong)x)))))));
        if (reward.ExpIds.Length > 0)
            parts.Add(Wire.Ld(3, Wire.Cat(
                Wire.Vi(1, 1),
                Wire.Vi(2, unchecked((ulong)level)),
                Wire.Ld(3, Wire.Pack(reward.ExpIds.Select(x => unchecked((ulong)x)))),
                Wire.Ld(4, Wire.Pack(reward.ExpCounts.Select(x => unchecked((ulong)x)))),
                Wire.Vi(5, 1))));
        return Wire.Cat(parts);
    }

    /// <summary>支持任意多来源（0=普通 / 1=首通 / 23=随机 / 52=训练 / 67=特权）的 <c>mid=186 G_Clt_BattleResult</c> 构造器。</summary>
    public static byte[] BuildMid186(string guid, long level, IReadOnlyList<StageService.RewardBucket> buckets)
    {
        var parts = new List<byte[]> { Wire.Ld(1, Utf8.Encode(guid)) };
        foreach (var b in buckets)
        {
            if (b.Ids.Length == 0) continue;
            parts.Add(Wire.Ld(3, BuildItemList(b.Source == 0 ? null : b.Source, level, b.Ids, b.Counts, b.Index)));
        }
        return Wire.Cat(parts);
    }

    /// <summary>把多个掉落桶统一并入存档（道具进 items，1000 指挥官经验折算为等级/经验与体力）。</summary>
    public static GrantResult GrantBuckets(OrderedMap data, IReadOnlyList<StageService.RewardBucket> buckets, long expire)
    {
        var granted = new List<(long, long)>();
        var actorExpTotal = 0L;
        foreach (var bucket in buckets)
        {
            for (var i = 0; i < bucket.Ids.Length; i++)
            {
                var id = bucket.Ids[i];
                var count = bucket.Counts[i];
                if (count <= 0) continue;
                if (id == ActorLevelTable.ItemActorExp)
                {
                    actorExpTotal += count;
                    continue;
                }
                var key = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var current = data.Map("items").Get(key) is List<object?> existing && existing.Count > 0
                    ? J.Int(existing[0]) : 0L;
                var expiry = data.Map("items").Get(key) is List<object?> e2 && e2.Count > 1 && J.Truth(e2[1])
                    ? J.Int(e2[1]) : expire;
                data.Map("items")[key] = new List<object?> { current + count, expiry };
                granted.Add((id, count));
            }
        }
        ActorExpGainResult? actorExp = actorExpTotal > 0 ? PlayerState.AddActorExp(data, actorExpTotal, expire) : null;
        return new GrantResult(granted, actorExp);
    }

    /// <summary>
    /// 把一次结算的奖励并入存档（普通道具进 items，1000 指挥官经验折算为等级/经验与体力），返回发放明细。
    /// </summary>
    public static GrantResult Grant(OrderedMap data, Reward reward, long expire)
    {
        var granted = new List<(long, long)>();
        var actorExpTotal = 0L;
        void Add(long id, long count)
        {
            if (count == 0) return;
            if (id == ActorLevelTable.ItemActorExp)
            {
                actorExpTotal += count;
                return;
            }
            var key = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var current = data.Map("items").Get(key) is List<object?> existing && existing.Count > 0
                ? J.Int(existing[0]) : 0L;
            var expiry = data.Map("items").Get(key) is List<object?> e2 && e2.Count > 1 && J.Truth(e2[1])
                ? J.Int(e2[1]) : expire;
            data.Map("items")[key] = new List<object?> { current + count, expiry };
            granted.Add((id, count));
        }
        for (var i = 0; i < reward.DropIds.Length; i++) Add(reward.DropIds[i], reward.DropCounts[i]);
        for (var i = 0; i < reward.ExpIds.Length; i++) Add(reward.ExpIds[i], reward.ExpCounts[i]);
        ActorExpGainResult? actorExp = actorExpTotal > 0 ? PlayerState.AddActorExp(data, actorExpTotal, expire) : null;
        return new GrantResult(granted, actorExp);
    }
}
