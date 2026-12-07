#nullable enable
using System.Collections.Frozen;

namespace NldServer.Domain;

/// <summary>
/// 专辑（<c>DataAlbum</c>）、角色图鉴阵营收集（<c>CharacterFileConfig</c>）及默认礼包码静态配置（源自 <c>hit_1.bin</c>）。
/// </summary>
public static class MiscData
{
    public readonly record struct ItemStack(long Id, long Count);

    public sealed record AlbumDef(
        long Id,
        bool DefaultUnlock,
        long ItemId,
        ItemStack[] CostItems);

    public sealed record FactionFileDef(
        long FactionId,
        long[] CharacterIds,
        ItemStack[] CollectRewards);

    public sealed record GiftCodeDef(
        string Code,
        ItemStack[] Rewards,
        long ExpireUnix,
        string Title);

    /// <summary>源自 <c>hit_1.bin</c> <c>cfg.ActorCfg.DataAlbum</c> 全部 5 条专辑配置。</summary>
    public static IReadOnlyList<AlbumDef> Albums { get; } =
    [
        new(0L, true, 0L, []),
        new(1L, true, 1200001L, []),
        new(2L, true, 1200002L, []),
        new(3L, true, 1200003L, []),
        new(5L, false, 1200005L, [new(ActorLevelTable.ItemDiamond, 170L)]),
    ];

    public static FrozenDictionary<long, AlbumDef> AlbumsById { get; } = Albums.ToFrozenDictionary(a => a.Id);

    /// <summary>源自 <c>hit_1.bin</c> <c>CharacterFileConfig</c> 可玩阵营（Type=0）及其角色列表。</summary>
    public static IReadOnlyList<FactionFileDef> Factions { get; } =
    [
        new(1L,
            [100001, 100002, 100003, 100004, 100005, 100006, 100007, 100008, 100009, 100010, 100011, 100012, 100013, 100014, 100016, 100061, 100062, 100086, 100087, 100088, 100089, 100090, 100101, 100103, 100106, 100107],
            [new(ActorLevelTable.ItemDiamond, 100L), new(ActorLevelTable.ItemGold, 20000L)]),
        new(2L,
            [100021, 100022, 100024, 100025, 100026, 100027, 100028, 100029, 100030, 100051, 100052, 100053, 100054, 100105, 100108],
            [new(ActorLevelTable.ItemDiamond, 100L), new(ActorLevelTable.ItemGold, 20000L)]),
        new(4L,
            [100031, 100032, 100033, 100034, 100035, 100047, 100071, 100072],
            [new(ActorLevelTable.ItemDiamond, 100L), new(ActorLevelTable.ItemGold, 20000L)]),
        new(5L,
            [100063, 100064, 100078, 100081, 100082, 100083, 100084, 100093, 100094, 100095, 100096, 100098, 100099],
            [new(ActorLevelTable.ItemDiamond, 100L), new(ActorLevelTable.ItemGold, 20000L)]),
        new(6L,
            [],
            [new(ActorLevelTable.ItemDiamond, 100L), new(ActorLevelTable.ItemGold, 20000L)]),
    ];

    public static FrozenDictionary<long, FactionFileDef> FactionsById { get; } = Factions.ToFrozenDictionary(f => f.FactionId);

    /// <summary>内置默认礼包码（也可由 <c>data-dir/giftcodes.json</c> 扩展覆盖）。</summary>
    public static IReadOnlyList<GiftCodeDef> DefaultGiftCodes { get; } =
    [
        new("CEDRUS2026", [new(ActorLevelTable.ItemDiamond, 600L), new(Consts.TICKET_ITEM, 10L), new(ActorLevelTable.ItemGold, 100000L)], 0L, "雪松纪念礼包"),
        new("WELCOME", [new(ActorLevelTable.ItemDiamond, 300L), new(Consts.TICKET_ITEM, 5L), new(ActorLevelTable.ItemGold, 50000L)], 0L, "准将迎新礼包"),
        new("VIP666", [new(ActorLevelTable.ItemDiamond, 1000L), new(Consts.TICKET_ITEM, 10L)], 0L, "指挥部补给礼包"),
        new("NLD888", [new(ActorLevelTable.ItemGold, 200000L), new(ActorLevelTable.ItemStamina, 120L)], 0L, "后勤物资礼包"),
    ];
}
