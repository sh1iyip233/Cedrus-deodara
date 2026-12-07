#nullable enable
using System.Collections.Frozen;
using NldServer.Json;
using NldServer.Sessions;

namespace NldServer.Domain;

/// <summary>
/// GM 后台前端展示用的元数据目录：汇总常用货币/道具名称、快捷资源包、角色、载具与关卡章节信息。
/// </summary>
public static class GmCatalog
{
    public sealed record KnownItem(long Id, string Name, string Category, long QuickAmount);
    public sealed record PresetPack(string Key, string Name, string Description, (long Id, long Count)[] Items);

    public static IReadOnlyList<KnownItem> CommonItems { get; } =
    [
        new(1, "卢布 / 金币", "货币", 100000),
        new(2, "打口磁带 / 钻石", "货币", 10000),
        new(3, "角色经验书", "养成", 50000),
        new(4, "指挥点数 / 体力", "货币", 500),
        new(7, "淡海糖果（+100体力/好感）", "消耗", 20),
        new(8, "军用单兵口粮（+100体力）", "消耗", 20),
        new(10, "角色通用兑换碎片", "养成", 500),
        new(11, "信用点（付费币）", "货币", 6480),
        new(12, "载具研发点", "载具", 50000),
        new(14, "友情点", "货币", 2000),
        new(27, "载具涂装币", "载具", 500),
        new(118, "星空纪念币", "货币", 1000),
        new(1000, "指挥官经验（直接升级）", "货币", 5000),
        new(104101, "基础养成材料", "养成", 200),
        new(105001, "进阶养成材料", "养成", 50),
        new(1110001, "单抽动员券", "抽卡", 50),
        new(1110101, "十连动员券", "抽卡", 10),
        new(1110002, "信号弹动员券", "抽卡", 50),
        new(1120001, "常驻动员兑换币", "抽卡", 200),
    ];

    public static FrozenDictionary<long, KnownItem> CommonItemsById { get; } =
        CommonItems.ToFrozenDictionary(i => i.Id);

    public static IReadOnlyList<PresetPack> Presets { get; } =
    [
        new("starter", "基础补给包", "金币 +50万、钻石 +10000、体力 +500、动员券 +50",
            [(1, 500000), (2, 10000), (4, 500), (1110001, 50)]),
        new("whale", "豪华抽卡包", "钻石 +100000、信用点 +32800、单抽券 +200、十连券 +20、信号弹券 +100",
            [(2, 100000), (11, 32800), (1110001, 200), (1110101, 20), (1110002, 100)]),
        new("cultivate", "养成物资包", "金币 +200万、角色经验 +50万、载具研发点 +20万、星空币 +5000",
            [(1, 2000000), (3, 500000), (12, 200000), (118, 5000)]),
    ];

    public static string ResolveItemName(long itemId)
    {
        if (CommonItemsById.TryGetValue(itemId, out var known))
            return known.Name;
        if (itemId is >= 100001 and <= 100999)
            return $"角色 #{itemId}";
        if (itemId is >= 101001 and <= 101999)
            return $"结业证书 #{itemId - 1000}";
        if (itemId is >= 10000101 and <= 10099999)
            return $"角色涂装 #{itemId / 100}-{itemId % 100:D2}";
        if (itemId is >= 300001 and <= 300999)
            return $"载具 #{itemId}";
        return $"道具 #{itemId}";
    }

    private static string FactionName(long factionId) => factionId switch
    {
        1 => "第一阵营",
        2 => "第二阵营",
        4 => "第四阵营",
        5 => "第五阵营",
        6 => "第六阵营",
        _ => "其他",
    };

    private static string VehicleTypeName(int type) => type switch
    {
        1 => "轻型载具",
        2 => "中型载具",
        4 => "重型载具",
        5 => "特种载具",
        6 => "突击载具",
        _ => $"类型 {type}",
    };

    private static string ChapterTypeName(int type) => type switch
    {
        0 => "主线章节",
        2 => "资源/日常",
        4 => "进阶副本",
        8 => "特殊训练",
        9 => "活动章节",
        _ => $"类型 {type}",
    };

    public static OrderedMap BuildCatalogPayload(ServerRuntime runtime)
    {
        var factionByChar = new Dictionary<long, long>();
        foreach (var f in MiscData.Factions)
            foreach (var cid in f.CharacterIds)
                factionByChar[cid] = f.FactionId;

        var items = CommonItems.Select(i => (object?)new OrderedMap
        {
            ["id"] = i.Id,
            ["name"] = i.Name,
            ["category"] = i.Category,
            ["quickAmount"] = i.QuickAmount,
        }).ToList();

        var presets = Presets.Select(p => (object?)new OrderedMap
        {
            ["key"] = p.Key,
            ["name"] = p.Name,
            ["description"] = p.Description,
            ["items"] = p.Items.Select(x => (object?)new OrderedMap { ["id"] = x.Id, ["count"] = x.Count }).ToList(),
        }).ToList();

        var cult = runtime.Cultivation;
        var allCharIds = new SortedSet<long>(cult.AllCharacterIds);
        foreach (var f in MiscData.Factions)
            foreach (var cid in f.CharacterIds)
                allCharIds.Add(cid);

        var characters = allCharIds.Select(cid =>
        {
            var fac = factionByChar.GetValueOrDefault(cid, 0L);
            return (object?)new OrderedMap
            {
                ["id"] = cid,
                ["star"] = (long)cult.GetCharStar(cid),
                ["factionId"] = fac,
                ["factionName"] = FactionName(fac),
                ["maxLevel"] = (long)cult.CharacterMaxLevel,
                ["maxBreak"] = (long)cult.GetMaxBreakLevel(cid),
                ["maxAwake"] = (long)cult.GetMaxAwakeLevel(cid),
                ["maxSkill"] = (long)cult.GetMaxSkillLevel(cid, 0),
                ["maxLikability"] = (long)cult.GetMaxLikabilityLevel(cid),
                ["skins"] = cult.GetSkinsForRole(cid).Select(s => (object?)new OrderedMap
                {
                    ["itemId"] = s.ItemId,
                    ["skinId"] = s.SkinId,
                }).ToList(),
            };
        }).ToList();

        var vehicles = VehicleData.Vehicles.Values.OrderBy(v => v.Id).Select(v => (object?)new OrderedMap
        {
            ["id"] = v.Id,
            ["vehicleType"] = (long)v.VehicleType,
            ["typeName"] = VehicleTypeName(v.VehicleType),
            ["tier"] = (long)v.VehicleLevel,
            ["unlockType"] = (long)v.UnlockType,
        }).ToList();

        var levelsByChapter = StageData.Levels.Values
            .GroupBy(l => l.ChapterId)
            .ToDictionary(g => g.Key, g => g.OrderBy(l => l.Id).ToArray());

        var chapters = StageData.Chapters.Values.OrderBy(c => c.Id).Select(c =>
        {
            var list = levelsByChapter.GetValueOrDefault(c.Id, []);
            return (object?)new OrderedMap
            {
                ["id"] = c.Id,
                ["type"] = (long)c.Type,
                ["typeName"] = ChapterTypeName(c.Type),
                ["activityId"] = c.ActivityId,
                ["levelCount"] = (long)list.Length,
                ["levels"] = list.Select(l => (object?)new OrderedMap
                {
                    ["id"] = l.Id,
                    ["groupId"] = l.GroupId,
                    ["staminaCost"] = (long)l.StaminaCost,
                }).ToList(),
            };
        }).ToList();

        return new OrderedMap
        {
            ["maxActorLevel"] = (long)ActorLevelTable.MaxLevel,
            ["commonItems"] = items,
            ["presets"] = presets,
            ["characters"] = characters,
            ["vehicles"] = vehicles,
            ["chapters"] = chapters,
        };
    }
}
