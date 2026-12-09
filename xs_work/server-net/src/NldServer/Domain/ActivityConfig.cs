using System.Collections.Frozen;
using System.Globalization;
using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 可选的活动热配置（加载自 <c>data-dir/activities.json</c>）。
/// 缺省时默认开启全套客户端可见活动（开服基础活动 + 耀斑组 + 边防支援 + 个人剧情组 + 角色试用 + 当前战令），
/// 并允许覆盖活动开关、时间窗、好感加成规则（<c>LikelyBonus</c>）、折扣规则与离线排行榜种子数据。
/// </summary>
public sealed class ActivityConfig
{
    public sealed record WindowOverride(long StartTime, long EndTime, long Status = ActivityData.StatusRunning);

    public sealed record RankSeedEntry(
        long ActorId,
        string Nickname,
        long Score,
        long HeadIcon = 1004,
        long Avatar = 100001,
        long Level = 30);

    /// <summary>
    /// 默认启用的活动 ID 列表：包含官服抓包 7 项基础活动、耀斑活动总览及子活动（组 200）、
    /// 边防支援（50001）、个人剧情活动及子活动（组 600）。
    /// </summary>
    public static readonly IReadOnlyList<long> DefaultEnabledIds =
    [
        10001L, 10002L, 10003L, 10004L, 10005L, 10008L,
        20100L, 20001L, 20002L, 20003L, 20004L, 20006L,
        34110L,
        50001L,
        60003L, 60001L, 60002L,
    ];

    public string FilePath { get; }
    public bool IsLoadedFromFile { get; }
    public IReadOnlyList<long> EnabledIds { get; }
    public FrozenSet<long> DisabledIds { get; }
    public FrozenDictionary<long, WindowOverride> WindowOverrides { get; }
    public FrozenDictionary<long, ActivityData.ActivityLikelyBonusDef> LikelyBonuses { get; }
    public FrozenDictionary<long, ActivityData.ActivityGachaDiscountDef> GachaDiscounts { get; }
    public FrozenDictionary<long, ActivityData.ActivityGachaDiscountDef> GachaDiscountsByPool { get; }
    public FrozenDictionary<long, RankSeedEntry[]> RankSeeds { get; }

    private ActivityConfig(
        string filePath,
        bool isLoadedFromFile,
        IReadOnlyList<long> enabledIds,
        FrozenSet<long> disabledIds,
        FrozenDictionary<long, WindowOverride> windowOverrides,
        FrozenDictionary<long, ActivityData.ActivityLikelyBonusDef> likelyBonuses,
        FrozenDictionary<long, ActivityData.ActivityGachaDiscountDef> gachaDiscounts,
        FrozenDictionary<long, RankSeedEntry[]> rankSeeds)
    {
        FilePath = filePath;
        IsLoadedFromFile = isLoadedFromFile;
        EnabledIds = enabledIds;
        DisabledIds = disabledIds;
        WindowOverrides = windowOverrides;
        LikelyBonuses = likelyBonuses;
        GachaDiscounts = gachaDiscounts;
        GachaDiscountsByPool = gachaDiscounts.Values
            .GroupBy(x => x.GachaId)
            .ToFrozenDictionary(g => g.Key, g => g.First());
        RankSeeds = rankSeeds;
    }

    public static ActivityConfig Empty { get; } = CreateDefault("");

    public static ActivityConfig CreateDefault(string filePath = "") => new(
        filePath,
        false,
        DefaultEnabledIds,
        FrozenSet<long>.Empty,
        FrozenDictionary<long, WindowOverride>.Empty,
        ActivityData.LikelyBonuses,
        ActivityData.GachaDiscounts,
        FrozenDictionary<long, RankSeedEntry[]>.Empty);

    public static ActivityConfig Load(string dataDir)
    {
        var path = Path.GetFullPath(Path.Combine(dataDir, "activities.json"));
        if (!File.Exists(path)) return CreateDefault(path);

        OrderedMap? root;
        try { root = PyJson.ReadFile(path) as OrderedMap; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or System.Text.DecoderFallbackException)
        { return CreateDefault(path); }

        if (root is null) return CreateDefault(path);

        var enabled = root.Get("enabledIds") is List<object?> ids ? ParseLongList(ids) : DefaultEnabledIds;

        var disabled = ParseLongList(root.Get("disabledIds")).ToFrozenSet();

        var overrides = new Dictionary<long, WindowOverride>();
        if (root.Get("windows") is OrderedMap wMap)
        {
            foreach (var (k, v) in wMap)
            {
                if (!long.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var aid)) continue;
                if (v is OrderedMap row)
                    overrides[aid] = new WindowOverride(row.Int("start"), row.Int("end"), row.Int("status", ActivityData.StatusRunning));
                else if (v is List<object?> { Count: >= 2 } arr)
                    overrides[aid] = new WindowOverride(J.Int(arr[0]), J.Int(arr[1]), arr.Count >= 3 ? J.Int(arr[2]) : ActivityData.StatusRunning);
            }
        }

        var likely = new Dictionary<long, ActivityData.ActivityLikelyBonusDef>(ActivityData.LikelyBonuses);
        if (root.Get("likelyBonuses") is OrderedMap lbMap)
        {
            foreach (var (k, v) in lbMap)
            {
                if (!long.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var aid) || v is not OrderedMap row) continue;
                var levelTypes = ParseLongList(row.Get("levelTypes")).Select(x => (int)x).ToArray();
                var bonus = row.Get("bonus") is double d ? d : row.Get("bonus") is long l ? (double)l : 1.0;
                var chars = ParseLongList(row.Get("characterIds")).ToFrozenSet();
                likely[aid] = new ActivityData.ActivityLikelyBonusDef(aid, levelTypes, bonus, chars);
            }
        }

        var discounts = new Dictionary<long, ActivityData.ActivityGachaDiscountDef>(ActivityData.GachaDiscounts);
        if (root.Get("gachaDiscounts") is OrderedMap gdMap)
        {
            foreach (var (k, v) in gdMap)
            {
                if (!long.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var aid) || v is not OrderedMap row) continue;
                var gid = row.Int("gachaId");
                if (gid <= 0) continue;
                var discountVal = row.Get("discount") is double d ? d : row.Get("discount") is long l ? (double)l : 0.8;
                discounts[aid] = new ActivityData.ActivityGachaDiscountDef(
                    aid,
                    gid,
                    row.Int("costItemId", ActorLevelTable.ItemDiamond),
                    row.Int("costItemCount", 96),
                    discountVal,
                    row.Int("viewItemCount", 120));
            }
        }

        var seeds = new Dictionary<long, RankSeedEntry[]>();
        if (root.Get("rankSeeds") is OrderedMap rsMap)
        {
            foreach (var (k, v) in rsMap)
            {
                if (!long.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var aid) || v is not List<object?> list) continue;
                var entries = new List<RankSeedEntry>(list.Count);
                foreach (var item in list)
                {
                    if (item is OrderedMap row)
                    {
                        entries.Add(new RankSeedEntry(
                            row.Int("actorId"),
                            J.Str(row.Get("nickname", "")),
                            row.Int("score"),
                            row.Int("headIcon", 1004),
                            row.Int("avatar", 100001),
                            row.Int("level", 30)));
                    }
                }
                seeds[aid] = entries.ToArray();
            }
        }

        return new ActivityConfig(
            path,
            true,
            enabled,
            disabled,
            overrides.ToFrozenDictionary(),
            likely.ToFrozenDictionary(),
            discounts.ToFrozenDictionary(),
            seeds.ToFrozenDictionary());
    }

    public IReadOnlyList<long> ResolveEnabledIds(long battlePassSeason)
    {
        var list = new List<long>(EnabledIds.Count + 1);
        foreach (var id in EnabledIds)
        {
            if (!DisabledIds.Contains(id) && !list.Contains(id))
                list.Add(id);
        }
        if (battlePassSeason > 0 && !DisabledIds.Contains(battlePassSeason) && !list.Contains(battlePassSeason))
            list.Add(battlePassSeason);
        return list;
    }

    public bool IsEnabled(long activityId, long battlePassSeason) => activityId > 0
        && !DisabledIds.Contains(activityId)
        && (activityId == battlePassSeason || EnabledIds.Contains(activityId));

    private static long[] ParseLongList(object? raw) =>
        raw is List<object?> list ? list.Select(J.Int).ToArray() : [];
}
