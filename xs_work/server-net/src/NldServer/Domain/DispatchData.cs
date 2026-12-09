using System.Collections.Frozen;

namespace NldServer.Domain;

/// <summary>
/// 营地资源派遣（<c>DataDispatchMap</c> / <c>DataDispatchConfig</c> / <c>DataDispatchBuff</c> / <c>DataRewardItems</c>
/// 及单位阵营映射表）的静态配置。
/// <para>
/// 全部数值直接取自游戏 Luban 配置表，客户端与服务端严格一致。
/// </para>
/// </summary>
public static class DispatchData
{
    public const int STATUS_NONE = 0;
    public const int STATUS_RUNNING = 1;
    public const int STATUS_FINISH = 2;
    public const int STATUS_CLAIM = 3;

    public const int BUFF_TYPE_REWARD_RATE = 1;
    public const int BUFF_TYPE_SHORTEN_TIME = 2;
    public const int BUFF_TYPE_ADD_REWARD = 3;

    public const long PREMIUM_LOGIC_ID = 27;
    public const long PREMIUM_BUFF_ID = 999;

    public const long SRC_DISPATCH = 53;
    public const long SRC_DISPATCH_FIRST = 61;
    public const long SRC_DISPATCH_ACCELERATE = 62;

    public const int OP_OK = 0;
    public const int OP_ACTOR_LEVEL_NOT_ENOUGH = 10011;
    public const int OP_DISPATCH_NOT_FINISH = 22050;
    public const int OP_DISPATCH_SCHEMA_NOT_EXIST = 22051;
    public const int OP_DISPATCH_NOT_EXIST = 22052;
    public const int OP_DISPATCH_STATUS_ERROR = 22053;
    public const int OP_DISPATCH_TEAMS_LIMIT = 22054;
    public const int OP_DISPATCH_SCHEMA_ERROR = 22055;
    public const int OP_DISPATCH_TEAM_RESTRICTION_ERROR = 22056;
    public const int OP_DISPATCH_UNIT_RUNNING = 22057;
    public const int OP_DISPATCH_NO_TEAMS = 22058;
    public const int OP_DISPATCH_MAP_NOT_EXIST = 22059;
    public const int OP_DISPATCH_ACCEL_SCHEMA_NOT_EXIST = 22060;
    public const int OP_DISPATCH_ACCEL_SCHEMA_ERROR = 22061;
    public const int OP_DISPATCH_COST_NOT_ENOUGH = 22062;
    public const int OP_DISPATCH_TEAM_PARAM_ERROR = 22063;
    public const int OP_DISPATCH_NOT_FINISHED = 22064;

    public sealed record DispatchMapDef(long Id, int FactionEnum);

    public sealed record DispatchBuffDef(long Id, int BuffType, long BuffValue);

    public sealed record DispatchConfigDef(
        long Id,
        long MapId,
        int MaxTeamsCount,
        string Unlocks,
        long[] BuffIds,
        long[] FirstRewardIds,
        long[] NormalRewardIds,
        long[] RewardIds,
        long DispatchTime,
        bool DynamicAccelerationCost,
        long AccelCurrencyId,
        long AccelBasePrice,
        string[] Restrictions);

    public sealed record DispatchRewardEntry(long ItemId, long Count, bool IsOptional);

    public static FrozenDictionary<long, DispatchMapDef> Maps { get; } = BuildMaps();
    public static FrozenDictionary<long, DispatchBuffDef> Buffs { get; } = BuildBuffs();
    public static FrozenDictionary<long, DispatchConfigDef> Configs { get; } = BuildConfigs();
    public static FrozenDictionary<long, DispatchRewardEntry[]> Rewards { get; } = BuildRewards();
    public static FrozenDictionary<long, int> CharacterFactions { get; } = BuildCharacterFactions();
    public static FrozenDictionary<long, int> VehicleFactions { get; } = BuildVehicleFactions();

    public static DispatchConfigDef? GetConfig(long id) => Configs.TryGetValue(id, out var cfg) ? cfg : null;
    public static DispatchMapDef? GetMap(long id) => Maps.TryGetValue(id, out var map) ? map : null;
    public static DispatchBuffDef? GetBuff(long id) => Buffs.TryGetValue(id, out var buff) ? buff : null;

    /// <summary>
    /// 查询单位（角色或载具）所属的阵营枚举（用于 <c>TeamFactionCount</c> 条件判定）。
    /// 返回 0 表示未知单位，不影响任何正数阵营计数。
    /// </summary>
    public static int GetUnitFaction(long unitId)
    {
        if (CharacterFactions.TryGetValue(unitId, out var charFaction)) return charFaction;
        if (VehicleFactions.TryGetValue(unitId, out var vehFaction)) return vehFaction;
        return 0;
    }

    private static FrozenDictionary<long, DispatchMapDef> BuildMaps()
    {
        long[] mapIds = [1, 2, 4, 5, 6];
        var dict = new Dictionary<long, DispatchMapDef>(mapIds.Length);
        foreach (var id in mapIds) dict[id] = new DispatchMapDef(id, (int)id);
        return dict.ToFrozenDictionary();
    }

    private static FrozenDictionary<long, DispatchBuffDef> BuildBuffs() =>
        new Dictionary<long, DispatchBuffDef>
        {
            [101] = new(101, BUFF_TYPE_REWARD_RATE, 10),
            [102] = new(102, BUFF_TYPE_REWARD_RATE, 20),
            [103] = new(103, BUFF_TYPE_REWARD_RATE, 30),
            [104] = new(104, BUFF_TYPE_REWARD_RATE, 40),
            [105] = new(105, BUFF_TYPE_REWARD_RATE, 50),
            [201] = new(201, BUFF_TYPE_SHORTEN_TIME, 10),
            [202] = new(202, BUFF_TYPE_SHORTEN_TIME, 20),
            [203] = new(203, BUFF_TYPE_SHORTEN_TIME, 30),
            [204] = new(204, BUFF_TYPE_SHORTEN_TIME, 40),
            [205] = new(205, BUFF_TYPE_SHORTEN_TIME, 50),
            [301] = new(301, BUFF_TYPE_ADD_REWARD, 941006),
            [PREMIUM_BUFF_ID] = new(PREMIUM_BUFF_ID, BUFF_TYPE_SHORTEN_TIME, 20)
        }.ToFrozenDictionary();

    private static FrozenDictionary<long, DispatchConfigDef> BuildConfigs()
    {
        long[] mapIds = [1, 2, 4, 5, 6];
        var dict = new Dictionary<long, DispatchConfigDef>(15);
        foreach (var mapId in mapIds)
        {
            for (var tier = 1; tier <= 3; tier++)
            {
                var id = mapId * 100L + tier;
                var unlocks = tier switch
                {
                    1 => "ActorLevel(18)",
                    2 => "ActorLevel(28)",
                    _ => "ActorLevel(38)"
                };
                var dispatchTime = tier switch
                {
                    1 => 21600L,
                    2 => 28800L,
                    _ => 36000L
                };
                var accelPrice = tier switch
                {
                    1 => 150L,
                    2 => 200L,
                    _ => 250L
                };
                var normalId = 8000000L + mapId * 10000L + tier * 100L + 1L;
                long[] rewardIds = (mapId, tier) switch
                {
                    (6, 1) or (6, 2) => [],
                    (6, 3) => [8060303L],
                    (_, 3) => [8000000L + mapId * 10000L + 302L, 8000000L + mapId * 10000L + 303L],
                    _ => [8000000L + mapId * 10000L + tier * 100L + 2L]
                };
                string[] restrictions =
                [
                    $"TeamFactionCount({mapId},2,99)",
                    $"TeamFactionCount({mapId},4,99)",
                    $"TeamFactionCount({mapId},6,99)"
                ];

                dict[id] = new DispatchConfigDef(
                    Id: id,
                    MapId: mapId,
                    MaxTeamsCount: 1,
                    Unlocks: unlocks,
                    BuffIds: [201, 201, 201],
                    FirstRewardIds: [],
                    NormalRewardIds: [normalId],
                    RewardIds: rewardIds,
                    DispatchTime: dispatchTime,
                    DynamicAccelerationCost: true,
                    AccelCurrencyId: 2L,
                    AccelBasePrice: accelPrice,
                    Restrictions: restrictions);
            }
        }
        return dict.ToFrozenDictionary();
    }

    private static FrozenDictionary<long, DispatchRewardEntry[]> BuildRewards()
    {
        var dict = new Dictionary<long, DispatchRewardEntry[]>();
        long[] mapIds = [1, 2, 4, 5, 6];
        foreach (var mapId in mapIds)
        {
            var bonusChar = mapId switch
            {
                1 => 100002L,
                2 => 100105L,
                4 => 100033L,
                5 => 100083L,
                _ => 0L
            };
            for (var tier = 1; tier <= 3; tier++)
            {
                var (gold, bookCount) = tier switch
                {
                    1 => (25200L, 6L),
                    2 => (33600L, 2L),
                    _ => (42000L, 2L)
                };
                var bookItemId = 102000L + mapId * 10L + tier;
                var normalId = 8000000L + mapId * 10000L + tier * 100L + 1L;
                dict[normalId] =
                [
                    new DispatchRewardEntry(1L, gold, IsOptional: false),
                    new DispatchRewardEntry(bookItemId, bookCount, IsOptional: false)
                ];

                if (bonusChar != 0)
                {
                    var optCharRewardId = 8000000L + mapId * 10000L + tier * 100L + 2L;
                    dict[optCharRewardId] = [new DispatchRewardEntry(bonusChar, 1L, IsOptional: true)];
                }
                if (tier == 3)
                {
                    var optTier3Id = 8000000L + mapId * 10000L + 303L;
                    dict[optTier3Id] = [new DispatchRewardEntry(104006L, 1L, IsOptional: true)];
                }
            }
        }
        return dict.ToFrozenDictionary();
    }

    private static FrozenDictionary<long, int> BuildCharacterFactions() =>
        new Dictionary<long, int>
        {
            [100001] = 1, [100002] = 1, [100003] = 1, [100004] = 1, [100005] = 1, [100006] = 1,
            [100007] = 1, [100008] = 1, [100009] = 1, [100010] = 1, [100011] = 1, [100012] = 1,
            [100013] = 1, [100014] = 1, [100015] = 1, [100016] = 1, [100021] = 2, [100022] = 2,
            [100024] = 2, [100025] = 2, [100026] = 2, [100027] = 2, [100028] = 2, [100029] = 2,
            [100030] = 2, [100031] = 4, [100032] = 4, [100033] = 4, [100034] = 4, [100035] = 4,
            [100047] = 4, [100051] = 2, [100052] = 2, [100053] = 2, [100054] = 2, [100061] = 1,
            [100062] = 1, [100063] = 5, [100064] = 5, [100071] = 4, [100072] = 4, [100078] = 5,
            [100081] = 5, [100082] = 5, [100083] = 5, [100084] = 5, [100085] = 5, [100086] = 1,
            [100087] = 1, [100088] = 1, [100089] = 1, [100090] = 1, [100093] = 5, [100094] = 5,
            [100095] = 5, [100096] = 5, [100098] = 5, [100099] = 5, [100101] = 1, [100103] = 1,
            [100105] = 2, [100106] = 1, [100107] = 1, [100108] = 2, [100406] = 6, [100407] = 6,
            [100408] = 6, [100409] = 6, [100410] = 6
        }.ToFrozenDictionary();

    private static FrozenDictionary<long, int> BuildVehicleFactions() =>
        new Dictionary<long, int>
        {
            [300001] = 1,  [300003] = 2,  [300004] = 1,  [300008] = 1,  [300009] = 1,  [300010] = 2,
            [300011] = 1,  [300012] = 5,  [300013] = 5,  [300017] = 2,  [300019] = 2,  [300020] = 5,
            [300021] = 5,  [300022] = 5,  [300023] = 5,  [300024] = 5,  [300025] = 5,  [300026] = 6,
            [300027] = 2,  [300028] = 2,  [300029] = 6,  [300030] = 6,  [300031] = 6,  [300032] = 6,
            [300035] = 6,  [300036] = 6,  [300037] = 6,  [300038] = 6,  [300039] = 6,  [300040] = 4,
            [300041] = 4,  [300042] = 4,  [300044] = 5,  [300051] = 6,  [300053] = 6,  [300054] = 5,
            [300056] = 1,  [300057] = 5,  [300058] = 2,  [300061] = 2,  [300062] = 4,  [300063] = 2,
            [300064] = 2,  [300065] = 2,  [300066] = 4,  [300085] = 6,  [300086] = 5,  [300087] = 5,
            [401000] = 15, [401001] = 15, [401002] = 15, [401003] = 15, [401004] = 15, [401005] = 15,
            [401100] = 15, [401101] = 15, [402000] = 15, [402001] = 15, [402100] = 15, [402101] = 15,
            [402102] = 15
        }.ToFrozenDictionary();
}
