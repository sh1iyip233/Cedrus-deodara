#nullable enable
using System.Collections.Frozen;

namespace NldServer.Domain;

/// <summary>
/// 军团 PVE（联合讨伐/棋盘推演）静态配置（源自 <c>hit_1.bin</c> <c>legioncfg_legionpvemap.json</c> 与 <c>legioncfg_legionpveseason.json</c>）。
/// </summary>
public static class LegionPveData
{
    public sealed record MapDef(
        long Id,
        int Level,
        long PrerequisiteMapId,
        int MaxTeams,
        long IdlePowerLimit,
        long CostItemId,
        int[] AllowedChessIds);

    private static readonly int[] DefaultChessIds = [0, 1, 2, 3, 4, 5, 6, 7, 10000];

    public static IReadOnlyList<MapDef> Maps { get; } =
    [
        new(10000L, 40, 0L, 4, 10000L, 0L, DefaultChessIds),
        new(10001L, 40, 0L, 3, 0L, 0L, DefaultChessIds),
        new(10002L, 40, 0L, 3, 0L, 0L, DefaultChessIds),
        new(10003L, 50, 10002L, 3, 0L, 0L, DefaultChessIds),
        new(10004L, 50, 10002L, 3, 0L, 0L, DefaultChessIds),
        new(10005L, 50, 10002L, 3, 0L, 0L, DefaultChessIds),
        new(10006L, 60, 10005L, 3, 0L, 0L, DefaultChessIds),
        new(10007L, 60, 10005L, 3, 0L, 0L, DefaultChessIds),
        new(10008L, 60, 10005L, 3, 0L, 0L, DefaultChessIds),
    ];

    public static FrozenDictionary<long, MapDef> MapsById { get; } = Maps.ToFrozenDictionary(m => m.Id);

    public static bool IsValidChessman(MapDef map, long chessId) =>
        chessId is >= 0 and <= int.MaxValue && map.AllowedChessIds.Contains((int)chessId);
}
